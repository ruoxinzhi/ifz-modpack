using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Config block. Ships enabled: with the entry gated on this switch, shipping it off
    /// meant a fresh install had no way to open the co-op panel at all. Setting it false
    /// still hides the menu button completely (the game then hides its own button).
    /// </summary>
    public class MultiplayerSection
    {
        public bool Enabled = true;
        public int Port = 7777;
        public string HostIp = "127.0.0.1";
        public string PlayerName = "";
        /// <summary>房间名，注册到联机大厅供别人搜索；留空则用默认名。</summary>
        public string RoomName = "";
        /// <summary>公开房间使用大厅、中转和 Steam 邀请。关闭时只使用局域网发现和 TCP 直连。</summary>
        public bool LobbyEnabled = true;
        /// <summary>大厅地址；逗号分隔多台，默认见 NetLobby.DefaultUrl（新加坡 + NobleHost）。</summary>
        public string LobbyUrl = NetLobby.DefaultUrl;
        public string CommandedFraction = "Bandits";
        public float TideStep = 0.25f;
        /// <summary>Seats are hostile to each other unless a truce is set.</summary>
        public bool Pvp = true;
        /// <summary>Wave size growth per extra seat (0 = every room as easy as solo).</summary>
        public float DifficultyPerPlayer = 0.5f;
        /// <summary>Share of a victim's stock one raid tick moves (0 disables looting).</summary>
        public float RaidShare = 0.03f;
    }

    /// <summary>
    /// Session lifecycle and native gameplay adapters, wired into Apply/Tick/RemoveAll.
    /// Room actions live in the native pause menu; units remain on the native world map.
    /// </summary>
    public static class NetPatches
    {
        private static MultiplayerSection _s;
        private static NetSession _session;
        private static readonly List<NetSession> _hostSessions = new List<NetSession>();
        private static NetSession[] _hostSessionSnapshot = new NetSession[16];
        private static readonly NetDelta _delta = new NetDelta();
        private static bool _hosting;
        private static int _roomGeneration, _nativeSavesInProgress;
        private static string _roomId = "";
        private static string _joinWorldId = "", _joinRoomId = "", _joinRelayCode = "";
        /// <summary>联机大厅注册信息；只有房主注册成功才非空。多台时它是第一台成功的那条。</summary>
        private static NetLobby.Registration _lobbyReg;
        private static readonly Dictionary<string, CloudflareWebRtcHost> _cloudflareHosts =
            new Dictionary<string, CloudflareWebRtcHost>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, NetLobby.Registration> _cloudflareRegistrations =
            new Dictionary<string, NetLobby.Registration>(StringComparer.OrdinalIgnoreCase);
        private static CloudflareWebRtcGuest _cloudflareGuest;
        private static System.Threading.CancellationTokenSource _cloudflareJoinCancel;
        /// <summary>每一台成功登记的大厅租约：房间号和 token 各台不同，注销时要逐台退。</summary>
        private static readonly List<NetLobby.Lease> _lobbyLeases = new List<NetLobby.Lease>();
        private static readonly object LobbyReleaseGate = new object();
        private static readonly HashSet<Task> LobbyReleases = new HashSet<Task>();
        private static bool _lobbyWorkOpen = true;
        private const int ShutdownCleanupWaitMs = 4500;
        private static readonly object LobbyRegistrationGate = new object();
        private static readonly List<NetLobby.Lease> PendingLobbyLeases = new List<NetLobby.Lease>();
        private sealed class LobbyRegistrationBatch
        {
            public readonly System.Threading.CancellationTokenSource Cancellation =
                new System.Threading.CancellationTokenSource();
            public int Workers;
            public bool Retired;
            public bool Disposed;
        }
        private static LobbyRegistrationBatch _lobbyRegisterBatch;
        private static readonly object PendingJoinGate = new object();
        private static readonly HashSet<NetLink> PendingJoinLinks = new HashSet<NetLink>();
        private static readonly HashSet<NetLobby.JoinTicket> PendingCloudflareTickets =
            new HashSet<NetLobby.JoinTicket>();
        /// <summary>
        /// This machine's seat in the room. The host owns p0; a guest learns its own seat
        /// from Welcome. Everything attributed to "me" reads this instead of assuming
        /// host-vs-guest, which stopped being a complete answer once a room had three.
        /// </summary>
        private static string _mySeat = "p0";
        private static bool _coopSaveSessionTracked;
        private static bool _coopStartedNewGame;
        private static string _coopInitialSaveId = "";
        /// <summary>Trade recipient, independent of the player selected for diplomacy.</summary>
        private static string _tradeCursor = "";

        /// <summary>Anything within this radius of a base is streamed at full rate.</summary>
        private const float InterestRadius = 300f;
        /// <summary>中距离档的外沿：600 米内每 2 tick 发一次。</summary>
        private const float MidInterestRadius = 600f;
        /// <summary>Last GameplayTime the siege clock saw (-1 = none yet).</summary>
        private static float _warClock = -1f;
        /// <summary>Last time the room was told about ongoing sieges.</summary>
        private static float _eventClock = -1f;
        private static float _deltaClock;
        private static float _sinceDelta;
        private static string _notice = "";
        private static float _noticeUntil;
        private static int _noticeRevision;
        private static float _groupClock;
        private static float _unitClock;
        private static float _combatClock;
        private static float _hordeClock;
        private static float _syncClock;
        private static bool _syncSeeded;
        private static bool _syncUrgent;
        private static List<WorldBuilding> _baseSnapshot;   // world as it was when we started hosting
        private static List<WorldBuilding> _lastSnapshot;   // last diffed state
        internal static IReadOnlyList<WorldBuilding> CurrentBuildings { get { return _lastSnapshot; } }
        // Building ops the per-message cap pushed out; owed to the peers next tick.
        private static readonly List<BuildingOp> _carriedOps = new List<BuildingOp>();
        private sealed class PendingBuilding
        {
            public BuildingOp Update;
            public int Retries;
        }
        private static readonly Dictionary<string, PendingBuilding> _pendingBuildings =
            new Dictionary<string, PendingBuilding>(StringComparer.Ordinal);
        private static int _buildingCursor;
        private static float _buildingRetryClock;
        private static float _slowClock;
        private static readonly Dictionary<string, NetCmd.SlowState> _lastSlowByOwner =
            new Dictionary<string, NetCmd.SlowState>();
        private static readonly Dictionary<string, float> _lastSlowFullByOwner =
            new Dictionary<string, float>();
        private static ushort _cmdId;
        private sealed class PendingOrder
        {
            public string Confirmation;
            public float SentAt;
            public long StartedAt;
            public byte Kind;
            public byte[] Payload;
            public NetGroups.LocalMove Move;
            public NetGroups.LocalMove ReplacedMove;
        }
        private const int MaxPendingOrders = 256;
        private const float OrderAckTimeout = 30f;
        private static readonly Dictionary<ushort, PendingOrder> _pendingOrders =
            new Dictionary<ushort, PendingOrder>();
        private static string _detachedNotice = "";
        // ---- 客人断线自动重连 ----
        // 主动退出（点「离开联机」）不重连；网络掉的才重连。
        // 服务端本来就保留断线席位（NetPeerRegistry），缺的只是客户端这一半。
        private const int MaxReconnectTries = 3;
        private static bool _reconnectAllowed;
        private static bool _retryRelayNext;
        private static string _reconnectReason = "";
        // ---- 断线宽限 ----
        // 客人掉线时不能立刻拆他的基地：他九十秒内可能自己接回来，那时座位、
        // 基地、钱包、停战都必须还在。超时只结束宽限记录，殖民地继续保留。
        private const float ReconnectGrace = 90f;
        private static readonly Dictionary<string, float> _awaySeats =
            new Dictionary<string, float>();
        private static int _reconnectTries;
        private static float _reconnectAt;
        private static int _rosterBaseRevision = -1;
        private static int _rosterOwnershipRevision = -1;
        private static string _lastHudText;
        private static bool _guestReadySent;
        private static bool _guestRecovery;
        private sealed class GuestCityLoad
        {
            public NetSession Session;
            public float QueuedAt, RequestedAt;
            public bool Requested, Started, Initialized;
        }
        private static GuestCityLoad _guestCityLoad;
        // A detached native load still owns its scene until gameplay can start.
        private static bool _guestScenePending;
        private static float _guestSceneDeadline;
        private const float CityTransitionTimeout = 30f, CityStartTimeout = 10f,
            CityLoadTimeout = NetSession.WorldLoadTimeoutSec;
        private static float _detachedUntil;
        private static bool _applied;

        public static bool SessionActive
        {
            get { return _hosting || (_session != null && _session.Active); }
        }

        public static bool Hosting { get { return _hosting; } }
        public static string NetworkLine(bool hosting)
        {
            if (hosting)
            {
                if (!NetServer.Running)
                    return "TCP " + (_s == null ? 7777 : _s.Port) + " 未在监听：" + NetServer.LastError;
                NetDiscovery.LanRoute[] routes = NetDiscovery.HostRoutes;
                if (routes == null) return "TCP " + NetServer.Port + " 正在监听；正在读取网卡地址";
                List<string> addresses = new List<string>();
                bool radmin = false;
                for (int i = 0; i < routes.Length; i++)
                {
                    addresses.Add(routes[i].Ip);
                    if (NetDiscovery.RoutePriority(routes[i].Ip) == 0) radmin = true;
                }
                return "TCP " + NetServer.Port + " 正在所有网卡监听"
                    + (addresses.Count == 0 ? "；未发现可分享的 IPv4 地址"
                        : "；IPv4 " + string.Join(", ", addresses.ToArray()))
                    + (radmin ? "；Radmin VPN 已发现" : "；未发现 Radmin VPN IPv4");
            }

            NetSession session = _session;
            if (session == null)
                return ConnectionPending ? "连接准备中" : "未连接；输入房主的虚拟 IPv4 和端口，或从局域网房间列表加入";
            string target = session.ConnectionTarget;
            string chosen = session.SelectedAddress;
            if (session.Phase == NetPhase.Active)
                return "已连通" + (chosen.Length > 0 ? "：" + chosen : target.Length > 0 ? "：" + target : "")
                    + "；" + NetView.RouteLabel(session.SelectedTransport, session.SelectedCandidateType)
                    + LatencyDetail(session);
            if (session.Phase == NetPhase.Dropped)
                return "连接已断开：" + session.Reason;
            return (session.Phase == NetPhase.Linking ? "正在尝试房主地址" : "TCP 已连通，正在验证 Mod 握手")
                + (chosen.Length > 0 ? " " + chosen : target.Length > 0 ? " " + target : "");
        }

        internal static string LatencyDetail(NetSession session)
        {
            if (session == null || !session.Active) return "";
            return (session.RttMs < 0 ? "" : "；往返 " + session.RttMs.ToString("0") + " ms")
                + (session.LastOrderMs < 0 ? "" : "；上次指令 " + session.LastOrderMs.ToString("0") + " ms");
        }

        internal static void AppendGuestTimings(System.Text.StringBuilder page)
        {
            var session = _session;
            if (_hosting || session == null || !session.Active) return;
            string heartbeat = session.RoundTrips?.Summary("心跳往返");
            string orders = session.OrderTimes?.Summary("指令回执");
            string queued = session.OrderQueueTimes?.Summary("客机等候处理回执");
            if (!string.IsNullOrEmpty(heartbeat)) page.AppendLine(heartbeat);
            if (!string.IsNullOrEmpty(orders)) page.AppendLine(orders);
            if (!string.IsNullOrEmpty(queued)) page.AppendLine(queued);
            if (_pendingOrders.Count != 0 || session.ExpiredOrders != 0)
                page.AppendLine("等待回执 " + _pendingOrders.Count + " 条，超时未收到 " + session.ExpiredOrders + " 条");
        }

        public static bool ConnectionPending
        {
            get { return _guestRecovery || _pendingSession == "join" || !_hosting && (_reconnectAllowed
                || _session != null && _session.Phase != NetPhase.Dropped && (!_session.Active || !_session.WorldSynchronized)); }
        }

        /// <summary>Whether this process is allowed to mutate authoritative gameplay state.</summary>
        public static bool WorldAuthority { get { return !_sessionActiveGuest; } }
        public static bool GuestCommandsReady
        { get { return !_hosting && _session != null && _session.Active && _session.WorldSynchronized && _guestReadySent && !_guestRecovery; } }

        private static bool _sessionActiveGuest
        {
            get { return !_hosting && (_guestRecovery || _guestReadySent
                || _guestCityLoad != null && _guestCityLoad.Requested || _session != null && _session.Active); }
        }

        public static string CurrentSeat { get { return _mySeat; } }

        /// <summary>
        /// A GUI-initiated session request that fires as soon as a map is loaded. The player
        /// picks a mode in the menu, the game loads a city, and the session opens itself once
        /// MapFingerprint is non-zero - no Alt key required.
        /// </summary>
        private static string _pendingSession;   // "host" | "join" | null

        public static string PendingSession { get { return _pendingSession; } }

        /// <summary>GUI entry: queue a session to open once the city is loaded.</summary>
        public static void RequestSession(string role)
        {
            if (role != "host" && role != "join") return;
            string refusal = SessionRequestRefusal(role);
            if (refusal != null) { PushNotice(refusal, 10f); return; }
            _pendingSession = role;
            _pendingSince = 0f;
            _pendingWarned = false;
            ModPackHud.SetNetLine(role == "host" ? "准备开房：进图后自动开始" : "正在准备连接房主，成功后自动加载城市");
            ModPackLog.Info("session requested from menu: " + role);
        }

        public static string SessionRequestRefusal(string role)
        {
            if (role == NetMenuConfig.RoleOff) return null;
            if (_guestRecovery) return "原联机世界已暂停。请先离开联机或回主菜单，再选择房间。";
            if (_hosting || NetServer.Running)
                return "你已经在主持房间。请先离开联机，再切换房间；新游戏或另一存档才有独立进度。";
            if (_pendingSession == NetMenuConfig.RoleJoin || _session != null || _reconnectAllowed)
                return "你已经在连接或加入房间。请先离开联机或取消重连，再选择其他房间。";
            return null;
        }

        public static void CancelPendingSession()
        {
            CancelPendingSession(false);
        }

        internal static void CancelPendingSession(bool shutdown)
        {
            CancelCloudflareGuest(shutdown);
            CancelPendingRelayLinks();
            _pendingSession = null;
            _pendingSince = 0f;
            _pendingWarned = false;
        }

        private static void CancelPendingRelayLinks()
        {
            NetLink[] links;
            lock (PendingJoinGate)
            {
                if (PendingJoinLinks.Count == 0) return;
                links = new NetLink[PendingJoinLinks.Count];
                PendingJoinLinks.CopyTo(links);
                PendingJoinLinks.Clear();
            }
            for (int i = 0; i < links.Length; i++)
                try { links[i].Dispose(); }
                catch (Exception) { }
        }

        private static void CancelCloudflareGuest(bool shutdown = false)
        {
            System.Threading.CancellationTokenSource cancel;
            NetLobby.JoinTicket[] tickets;
            lock (PendingJoinGate)
            {
                cancel = _cloudflareJoinCancel;
                _cloudflareJoinCancel = null;
                tickets = PendingCloudflareTickets.Count == 0
                    ? new NetLobby.JoinTicket[0]
                    : new NetLobby.JoinTicket[PendingCloudflareTickets.Count];
                PendingCloudflareTickets.CopyTo(tickets);
                PendingCloudflareTickets.Clear();
            }
            if (cancel != null) try { cancel.Cancel(); } catch (Exception) { }
            for (int i = 0; i < tickets.Length; i++)
                NetLobby.ReleaseReservation(tickets[i]);
            CloudflareWebRtcGuest guest = _cloudflareGuest;
            _cloudflareGuest = null;
            if (guest == null) return;
            if (!guest.IsReady || shutdown)
            {
                guest.Dispose();
                return;
            }
            // A ready guest's link has been handed to NetSession. Keep the native
            // channel alive briefly so its queued Bye can flush before disposal.
            if (!QueueLobbyWork(delegate
            {
                System.Threading.Thread.Sleep(350);
                try { guest.Dispose(); } catch (Exception) { }
            }))
                try { guest.Dispose(); } catch (Exception) { }
        }

        public static string PeerName
        {
            get { return _session == null ? "" : _session.PeerName; }
        }

        // ----------------------------------------------------------- apply

        internal static bool MenuReady { get { return _applied && _s != null && _s.Enabled; } }

        internal static bool TryApplyMenuSettings(Dictionary<string, object> changes)
        {
            if (!MenuReady || !(bool)changes["Enabled"]) return false;
            // _s is the runner's live Multiplayer section. Only update keys committed by this form.
            _s.Port = (int)changes["Port"];
            object value;
            if (changes.TryGetValue("HostIp", out value)) _s.HostIp = (string)value;
            if (changes.TryGetValue("PlayerName", out value)) _s.PlayerName = (string)value;
            if (changes.TryGetValue("RoomName", out value)) _s.RoomName = (string)value;
            if (changes.TryGetValue("LobbyEnabled", out value)) _s.LobbyEnabled = (bool)value;
            return true;
        }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled)
            {
                RemoveAll();
                return 0;
            }
            MultiplayerSection section = cfg.Multiplayer;
            if (section == null || !section.Enabled)
            {
                RemoveNetworkHooks(true);
                return 0;
            }
            OpenPostedWork();
            OpenLobbyWorkGate();
            NetLobby.OpenBackgroundReleases();
            _s = section;
            _applied = NetHost.Bind() | NetWorld.Bind();
            SteamP2P.AcceptIncoming = delegate { return _hosting && _s.LobbyEnabled && CanAcceptHostSession(); };
            NetTreasury.Bind();
            NetCatalogue.Load();
            NetBuild.Bind();
            NetLabor.Bind();
            NetSync.Bind();
            NetAdopt.Bind();
            NetClock.Bind();
            NetClock.GuestMode = delegate { return _sessionActiveGuest; };
            NetClock.SendRequest = delegate(byte speed) { Issue(NetCmd.EncTimeSpeed(speed, NextId())); };
            NetGameplay.SubmitFaction = delegate(byte faction, int issued, byte choice)
            { return Issue(NetCmd.EncFactionDecision(faction, issued, choice, NextId())); };
            NetClock.InstallInput();
            NetUnits.Bind();
            NetUnits.Spawn = delegate(UnitState state)
            { return _guestReadySent ? NetPopulation.SpawnMirror(state) : null; };
            NetCombat.Bind();
            NetGroups.Bind();
            NetHorde.Bind();
            NetNative.Bind();
            NetNative.ShouldRoute = delegate { return _sessionActiveGuest; };
            NetNative.OrderBuild = delegate(string draftId, string kind, float nx, float nz)
            {
                Issue(NetCmd.EncBuild(draftId, kind, nx, nz, NextId()));
            };
            NetNative.OrderBuildGeometry = delegate(string draftId, string kind, float nx, float nz,
                                                    float rotation, float scaleX)
            {
                Issue(NetCmd.EncBuild(draftId, kind, nx, nz, NextId(), rotation, scaleX));
            };
            NetNative.OrderBuildRequest = delegate(string draftId, string kind, float nx, float nz,
                                                   float rotation, float scaleX, int localHandle)
            {
                ushort request = NextId();
                NetPredict.BindRequest(request, localHandle);
                if (!Issue(NetCmd.EncBuild(draftId, kind, nx, nz, request, rotation, scaleX)))
                    NetPredict.OnResult(request, false, null);
            };
            NetNative.OrderAdopt = delegate(string draftId, float nx, float nz)
            {
                Issue(NetCmd.EncAdopt(draftId, nx, nz, NextId()));
            };
            NetNative.OrderAdoptRequest = delegate(string draftId, float nx, float nz)
            {
                ushort request = NextId();
                return Issue(NetCmd.EncAdopt(draftId, nx, nz, request)) ? request : (ushort)0;
            };
            NetNative.OrderPartial = delegate(string draftId, string buildingId,
                                              bool horizontal, float share, bool extra)
            {
                Issue(NetCmd.EncPartialAdapt(draftId, buildingId, horizontal, share, extra,
                                             NextId()));
            };
            NetNative.OrderPartialGeometry = delegate(string draftId, string buildingId,
                bool horizontal, float share, bool extra, float length, float rotation)
            { Issue(NetCmd.EncPartialAdapt(draftId, buildingId, horizontal, share, extra, NextId(), length, rotation)); };
            NetNative.OrderPartialRequest = delegate(string draftId, string buildingId,
                bool horizontal, float share, bool extra, float length, float rotation)
            {
                ushort request = NextId();
                return Issue(NetCmd.EncPartialAdapt(draftId, buildingId, horizontal, share, extra, request, length, rotation))
                    ? request : (ushort)0;
            };
            NetNative.RegisterLocal = delegate(object structure, string draftId,
                                              string kind, float nx, float nz)
            {
                int localHandle = NetBuild.AdoptLocal(structure, draftId, kind, nx, nz);
                NetPredict.Remember(draftId, nx, nz, localHandle);
                return localHandle;
            };
            NetInputGuard.Restricted = delegate { return _sessionActiveGuest; };
            NetInputGuard.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetHeadquarters.GuestMode = delegate { return _sessionActiveGuest; };
            NetHeadquarters.HostMode = delegate { return SessionActive && _hosting; };
            NetHeadquarters.MySeat = delegate { return _mySeat; };
            NetHeadquarters.SendClaim = delegate(object building, float partial, bool horizontal)
            {
                if (!SessionActive) return 0;
                float x, z;
                if (!NetPick.PositionOf(building, out x, out z)) return 0;
                ushort id = NextId();
                float current, length, rotation; bool style;
                NetBasesPatches.ReadGeometry(building, out current, out style, out length, out rotation);
                NetMessage claim = NetCmd.EncClaimSelected(NetHeadquarters.Key(building), x, z,
                    _mySeat, partial, horizontal, id, length, rotation);
                if (_hosting)
                {
                    string error = RunLocal(claim);
                    if (!string.IsNullOrEmpty(error)) { Refuse(error); return 0; }
                    BroadcastRoster();
                }
                else if (!Issue(claim)) return 0;
                return id;
            };
            NetHeadquarters.Install();
            NetBuild.BuilderSource = delegate(float bx, float bz)
            {
                return NetLabor.Near(bx, bz, NetLabor.Reach);
            };
            NetCoop.Arm();
            NetEconomy.Active = delegate { return SessionActive; };
            NetEconomy.Install();
            NetPopulation.Active = delegate { return SessionActive; };
            NetPopulation.GuestMode = delegate { return _sessionActiveGuest; };
            NetPopulation.Install();
            // Two-base layer: only meaningful while hosting with a live session. The
            // guest's orders land in this authoritative world, so both bases live here.
            NetBasesPatches.Active = delegate
            {
                return SessionActive && _hosting && NetBases.Count > 0;
            };
            NetBasesPatches.StructureOf = delegate(string owner)
            {
                NetBases.Base b = NetBases.Of(owner);
                return b == null ? null : b.Structure;
            };
            NetBasesPatches.CurrentDay = delegate { return NetClock.LocalDay(); };
            int baseHooks = NetBasesPatches.Apply();
            NetRecruit.OwnerOf = NetCoop.OwnerOfStructure;
            NetRecruit.OnSquadReady = delegate(object group, string owner)
            {
                if (group == null) return;
                // The barracks decides the squad's seat. Unknown barracks means the host's
                // own build, which is exactly the p0 fallback.
                string seat = string.IsNullOrEmpty(owner) ? _mySeat : owner;
                int handle = _hosting ? NetHost.HandleOf(group) : 0;
                if (handle != 0) NetCoop.BindSquad(handle, seat);
                // Only this machine's own squads enter this machine's labour corps; a
                // guest's squad showing up in the host's corps was a 1v1 relic.
                NetLabor.Enlist(group);
                string name = GameplayPresentation.TargetName(group);
                string notice = "新小队训练完成"
                    + (name == "所选小队" ? "" : "「" + name + "」") + "，已经归你指挥。";
                GameplayPresentation.RecordEvent(seat, "训练完成", notice, 0f);
            };
            NetRecruit.MySeat = delegate { return _mySeat; };
            // The guest presses the game's own "create squad" button; the order is carried
            // to the world that actually owns the workers and the weapons.
            NetRecruit.GuestMode = delegate { return _sessionActiveGuest; };
            NetRecruit.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetRecruit.SendRecruit = delegate(float rx, float rz, string owner,
                                              int weapon, int gear, int[] skills)
            {
                Issue(NetCmd.EncSquadRecruit(rx, rz, owner, weapon, gear, skills, NextId()));
            };
            NetRecruit.SendRecruitEx = delegate(float rx, float rz, string owner,
                                                int weapon, int gear, int[] skills, int training)
            {
                Issue(NetCmd.EncSquadRecruit(rx, rz, owner, weapon, gear, skills, training, NextId()));
            };
            NetRecruit.Notify = PushNotice;
            int recruitHooks = NetRecruit.Apply();

            // Native squad orders: the guest clicks the ground, the host hears about it.
            // No hotkey involved - this is the same call the game makes for a click.
            NetOrders.GuestMode = delegate { return _sessionActiveGuest; };
            NetOrders.Active = delegate { return SessionActive; };
            NetOrders.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetOrders.CanControl = delegate(object group)
            {
                if (!SessionActive) return true;
                if (_hosting && NetCoop.OwnerOfGroup(group) == null) NetHost.AttributePlayerSquads();
                return NetCoop.OwnerOfGroup(group) == _mySeat;
            };
            NetOrders.HandleOf = delegate(object group)
            { return _hosting ? NetHost.HandleOf(group) : NetGroups.HandleOf(group); };
            NetOrders.SendMove = delegate(int handle, float mx, float mz)
            {
                Issue(NetCmd.EncSquadMove(handle, mx, mz, NextId()));
            };
            NetOrders.SendGround = delegate(NetOrders.GroundMove move)
            {
                ushort request = NextId();
                if (!IssueWithFeedback(NetCmd.EncGroundMove(move, request), null, false)) return false;
                move.Request = request;
                return true;
            };
            NetOrders.SendIntent = delegate(NetOrders.Intent intent)
            {
                ushort request = NextId();
                PendingOrder pending;
                if (Issue(NetCmd.EncSquadIntent(intent, request)) && !intent.Queued
                    && _pendingOrders.TryGetValue(request, out pending))
                    pending.ReplacedMove = NetGroups.CurrentLocalMove(intent.Handle);
            };
            NetOrders.SendRename = delegate(int handle, string name)
            { Issue(NetCmd.EncSquadRename(handle, name, NextId())); };
            NetOrders.PlayerOrderGiven = GameplayPresentation.ReplacementOrderGiven;
            NetOrders.Say = PushNotice;
            int orderHooks = NetOrders.Apply();
            NetStructureOrders.Active = delegate { return SessionActive; };
            NetStructureOrders.GuestMode = delegate { return _sessionActiveGuest; };
            NetStructureOrders.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetStructureOrders.MySeat = delegate { return _mySeat; };
            NetStructureOrders.Submit = delegate(NetStructureOrders.Intent intent)
            { Issue(NetCmd.EncStructureIntent(intent, NextId())); };
            NetStructureOrders.Say = PushNotice;
            NetStructureOrders.Broadcast = NetRoom.Broadcast;
            NetStructureOrders.Install();
            NetWorkOrders.Active = delegate { return SessionActive; };
            NetWorkOrders.GuestMode = delegate { return _sessionActiveGuest; };
            NetWorkOrders.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetWorkOrders.MySeat = delegate { return _mySeat; };
            NetWorkOrders.Submit = delegate(NetWorkOrders.Intent intent)
            { Issue(NetCmd.EncWorkIntent(intent, NextId())); };
            NetWorkOrders.Say = PushNotice;
            NetWorkOrders.Install();
            NetAreaWorks.Active = delegate { return SessionActive; };
            NetAreaWorks.GuestMode = delegate { return _sessionActiveGuest; };
            NetAreaWorks.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetAreaWorks.MySeat = delegate { return _mySeat; };
            NetAreaWorks.Submit = delegate(NetAreaWorks.Intent intent) { Issue(NetAreaWorks.EncodeIntent(intent, NextId())); };
            NetAreaWorks.Publish = NetRoom.Broadcast;
            NetAreaWorks.Say = PushNotice;
            NetAreaWorks.Install();
            NetVehicleRepairs.Active = delegate { return SessionActive; };
            NetVehicleRepairs.GuestMode = delegate { return _sessionActiveGuest; };
            NetVehicleRepairs.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetVehicleRepairs.MySeat = delegate { return _mySeat; };
            NetVehicleRepairs.Submit = delegate(NetVehicleRepairs.Intent intent) { Issue(NetVehicleRepairs.Encode(intent, NextId())); };
            NetVehicleRepairs.Publish = NetRoom.Broadcast;
            NetVehicleRepairs.Say = PushNotice;
            NetVehicleRepairs.Install();
            NetConstructionOrders.Active = delegate { return SessionActive; };
            NetConstructionOrders.GuestMode = delegate { return _sessionActiveGuest; };
            NetConstructionOrders.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetConstructionOrders.MySeat = delegate { return _mySeat; };
            NetConstructionOrders.Submit = delegate(NetConstructionOrders.Intent intent) { Issue(NetConstructionOrders.Encode(intent, NextId())); };
            NetConstructionOrders.Publish = NetRoom.Broadcast;
            NetConstructionOrders.Say = PushNotice;
            NetConstructionOrders.Install();
            NetLoot.SendDiscard = delegate(string target, string person, string resource, float amount)
            {
                return Issue(NetCmd.EncLootDiscard(target, person, resource, amount, NextId()));
            };
            NetLoot.Say = PushNotice;
            NetLoot.Install();
            NetPower.Active = delegate { return SessionActive; };
            NetPower.GuestMode = delegate { return _sessionActiveGuest; };
            NetPower.CanSend = delegate { return GuestCommandsReady && _pendingOrders.Count < MaxPendingOrders; };
            NetPower.MySeat = delegate { return _mySeat; };
            NetPower.Submit = delegate(NetPower.Intent intent) { Issue(NetPower.Encode(intent, NextId())); };
            NetPower.Publish = NetRoom.Broadcast;
            NetPower.Say = PushNotice;
            NetPower.Install();

            // Session commands live in the pause menu, not on Alt+ letters.
            NetMenus.SessionActive = delegate { return SessionActive; };
            NetMenus.ConnectionPending = delegate { return ConnectionPending; };
            NetMenus.CommandsReady = delegate { return _hosting || GuestCommandsReady; };
            NetMenus.CommandPending = HasPendingCommand;
            NetMenus.ConnectionStage = ConnectionStageLine;
            NetMenus.Hosting = delegate { return _hosting; };
            NetMenus.MySeat = delegate { return _mySeat; };
            NetMenus.IdentityCode = delegate { return !_hosting && _session != null && _session.Active ? _session.IdentityCode : ""; };
            NetMenus.StatusLine = delegate
            {
                if (NetSelfTest.Running) return "模拟客机自检：" + NetSelfTest.Stage;
                if (_guestRecovery && !_reconnectAllowed && _session == null)
                    return "连接已中断，原联机世界已暂停。请回主菜单重新加入。";
                if (ConnectionPending)
                {
                    if (_reconnectAllowed && _session == null)
                        return _guestScenePending ? LoadingBeforeReconnect : "正在等待重连房主，可以取消连接。";
                    return _session != null && _session.Active ? "正在加载城市和同步世界，请稍等…"
                        : "正在连接房主，可以取消加入。";
                }
                string live = NetView.HudLine(SessionActive, PeerName,
                    _session == null ? -1f : _session.RttMs, NetPact.AtPeace,
                    _hosting, NetBases.Count > 0 ? NetBases.Line() : "",
                    _session == null ? "tcp" : _session.SelectedTransport,
                    _session == null ? "direct" : _session.SelectedCandidateType);
                if (!string.IsNullOrEmpty(live)) return live;
                // Not connected yet: say which stage we are at instead of a bare 未连接.
                if (_pendingSession == "host") return "等待开局（房主）· 进图后自动开房";
                if (_pendingSession == "join") return "等待开局（客机）· 进图后自动连接";
                if (_hosting) return "已在监听：端口 " + (_s == null ? 0 : _s.Port) + " · 还没人进来";
                return "未联机";
            };
            NetMenus.ShowDiag = delegate { ToggleDiag(); };
            NetMenus.RunSelfTest = delegate
            {
                if (!NetSelfTest.Start())
                {
                    Refuse(NetSelfTest.Running ? "模拟客机自检正在运行。"
                        : "模拟客机自检启动失败，请查看 IFZ.ModPack.log。", 8f);
                    return;
                }
                PushNotice("正在让模拟客机连接本机，检查握手、初始状态和心跳。", 8f);
            };
            NetSelfTest.OnCompleted = delegate(NetSelfTest.Result result)
            {
                ModPackLog.Info("network self-test " + (result.Passed ? "passed: " : "failed: ")
                                + result.Summary);
                ShowSelfTestResult();
            };
            NetMenus.TideUp = delegate
            {
                if (_hosting) { if (NativeSaveBlocked()) Refuse("房主正在存档，暂时不能改变世界状态"); else NetPact.SetTide(NetPact.Tide + _s.TideStep); }
                else Issue(NetCmd.EncTide(NetPact.Tide + _s.TideStep, NextId()));
            };
            NetMenus.TideDown = delegate
            {
                if (_hosting) { if (NativeSaveBlocked()) Refuse("房主正在存档，暂时不能改变世界状态"); else NetPact.SetTide(NetPact.Tide - _s.TideStep); }
                else Issue(NetCmd.EncTide(NetPact.Tide - _s.TideStep, NextId()));
            };
            // Per-seat relation. The old button flipped one global flag, which cannot say
            // "A and B are allied against C" - the whole reason the matrix exists.
            NetMenus.SelectTradeTarget = delegate(string owner)
            {
                if (string.IsNullOrEmpty(owner) || owner == _mySeat)
                { Refuse("请选择另一位玩家作为收货人。"); return; }
                _tradeCursor = owner;
                PushNotice("收货人：" + NetPeerRegistry.NameOf(owner), 5f);
            };
            NetMenus.TradeTarget = delegate { return _tradeCursor; };
            NetMenus.OfferAlliance = delegate(string owner)
            {
                if (string.IsNullOrEmpty(owner) || owner == _mySeat) return;
                if (_hosting && !NativeSaveBlocked())
                {
                    string error = NetPact.TryOfferAlliance(_mySeat, owner);
                    if (!string.IsNullOrEmpty(error)) Refuse(error); else BroadcastRoster();
                }
                else Issue(NetCmd.EncAlliance(NetCmd.OfferAlliance, owner, NextId()));
            };
            NetMenus.AcceptAlliance = delegate(string owner)
            {
                if (string.IsNullOrEmpty(owner) || owner == _mySeat) return;
                if (_hosting && !NativeSaveBlocked())
                {
                    string error = NetPact.TryAcceptAlliance(_mySeat, owner);
                    if (!string.IsNullOrEmpty(error)) Refuse(error); else BroadcastRoster();
                }
                else Issue(NetCmd.EncAlliance(NetCmd.AcceptAlliance, owner, NextId()));
            };
            NetMenus.LeaveAlliance = delegate
            {
                if (_hosting && !NativeSaveBlocked()) { NetPact.LeaveAlliance(_mySeat); BroadcastRoster(); }
                else if (_hosting) { Refuse("房主正在存档，暂时不能改变外交状态"); }
                else Issue(NetCmd.EncAlliance(NetCmd.LeaveAlliance, "", NextId()));
            };
            NetMenus.SetTruceWith = delegate(string who, bool peace)
            {
                NetMessage command = NetCmd.EncTruceSeat(who, peace, NextId());
                if (_hosting)
                {
                    string error = RunLocal(command);
                    if (error != null) { Refuse(error); return; }
                    BroadcastRoster();
                }
                else
                {
                    Issue(command);
                    return;
                }
                PushNotice((peace ? "已与 " : "已向 ") + NetPeerRegistry.NameOf(who)
                           + (peace ? " 停战" : " 宣战"), 8f);
            };
            NetMenus.GiftFood = delegate
            {
                Issue(NetCmd.EncGift("res_food_rations", 10f, false, NextId()));
            };
            NetMenus.GiftAmmo = delegate
            {
                Issue(NetCmd.EncGift("res_ammo", 10f, false, NextId()));
            };
            // The building you last opened a panel on is the subject - selecting a
            // building is already a native action, so no cursor coordinate is needed.
            NetMenus.ClaimBase = delegate
            {
                if (_hosting && NetBases.Of(_mySeat) != null)
                {
                    Refuse("你已经有总部，无需重新认领。", 8f);
                    return;
                }
                if (!NetHeadquarters.BeginSelection())
                    Refuse("总部界面尚未就绪，请等待城市和房间状态加载完成。", 12f);
                else NetMenus.ReturnToWorld();
            };
            NetMenus.Leave = delegate { CancelConnectionOrLeave("left by player"); };
            NetMenus.ChatHistory = delegate { return NetChat.History; };
            NetMenus.SendChat = delegate(string line, int submission)
            {
                if (_hosting)
                {
                    string formatted, reason;
                    if (!NetChat.TryAccept(_mySeat, NetPeerRegistry.NameOf(_mySeat), line,
                                           UnityEngine.Time.unscaledTime, out formatted, out reason))
                    { NetMenus.AcknowledgeChat(submission, false, reason); return; }
                    NetRoom.Broadcast(new NetMessage(NetMsg.Chat,
                        new NetWriter().Text(formatted).Build()));
                    NetView.ShowChat(formatted);
                    NetMenus.AcknowledgeChat(submission, true, null);
                }
                else if (_session != null && _session.Active)
                    _session.SendChat(line, submission);
                else
                    Refuse("连接已断开，消息未发送；输入内容已保留。");
            };
            // Moderation: the host removes a seat, optionally keeping it out for good.
            // Both are host-only because only the host owns the sockets.
            // Physical trade with the seat the relation cursor points at. The bundle is
            // fixed so a click cannot empty a stockroom by accident.
            NetMenus.ContributeObjective = delegate
            {
                float left = NetObjective.Current == null
                    ? 0f : NetObjective.Current.Goal - NetObjective.Current.Pool;
                float amount = left < 10f ? left : 10f;
                if (amount <= 0f) { Refuse("当前没有可捐赠的全房任务。"); return; }
                NetMessage cmd = NetCmd.EncContribute(amount, NextId());
                if (!_hosting) { Issue(cmd); return; }
                string res = RunLocal(cmd);
                if (!string.IsNullOrEmpty(res)) Refuse(res);
                else PushNotice("已捐 " + amount.ToString("0") + " 给全房任务", 6f);
            };
            NetMenus.ObjectiveLine = delegate { return NetObjective.Line(); };
            // 里程碑挂在「你是谁」那一行：任务行和它挤在一起会溢出 540px 的容器
            // （实测两段合计 689px），而名字那一行有富余。
            NetMenus.MilestoneLine = delegate { return NetMilestone.Line(GameBridge.Day); };
            NetMenus.RoomCode = CurrentInvite;
            NetMenus.CopyRoomCode = delegate(string displayed)
            {
                string text = CurrentInvite();
                if (displayed != text)
                {
                    Refuse("邀请已变化，请确认新地址后再复制。");
                    return;
                }
                if (string.IsNullOrEmpty(text))
                {
                    Refuse(_hosting ? "邀请尚未就绪，请稍后再复制。" : "请向房主获取邀请。");
                    return;
                }
                if (CopyToClipboard(text))
                    PushNotice(CopiedInviteHint(text, IsDirectoryInvite(text)), 10f);
                else Refuse("未能写入剪贴板。请手动分享邀请：" + text, 10f);
            };
            NetMenus.ScoreLine = delegate { return _hosting ? NetWar.ScoreLine() : _remoteWarLine ?? "战功：等待房主同步"; };
            NetMenus.NetWarSiegeLine = delegate { return _hosting ? NetWar.SiegeLine(_mySeat) : _remoteSiegeLine ?? ""; };
            NetMenus.TradeStatus = delegate
            {
                return _hosting ? LocalTradeStatus(_mySeat) : _remoteTradeLine ?? "等待房主同步车队状态";
            };
            NetMenus.TradeOffers = delegate { return NetTradeProtocol.Snapshot(_mySeat, _hosting); };
            NetMenus.AnswerTrade = delegate(string offerId, NetTradeConsent.Decision decision)
            {
                NetMessage command = NetCmd.EncTradeDecision(offerId, decision, NextId());
                if (!_hosting) { Issue(command); return; }
                string error = RunLocal(command);
                if (error != null) Refuse(error, 10f);
                else PushNotice(decision == NetTradeConsent.Decision.Accept ? "已接受贸易，车队出发。"
                    : decision == NetTradeConsent.Decision.Reject ? "已拒绝贸易。" : "已撤回贸易提案。", 8f);
            };
            NetMenus.SubmitTrade = delegate(NetMenus.TradeTerms draft)
            {
                if (draft == null || HasPendingCommand(NetCmd.Trade)) return false;
                NetMessage command = NetCmd.EncTrade(draft.Recipient, draft.Give, draft.GiveAmount,
                    draft.Want, draft.WantAmount, draft.Escort, NextId());
                bool sent = Issue(command);
                if (sent && _hosting) PushNotice("贸易提案已发给 " + NetPeerRegistry.NameOf(draft.Recipient) + "，等待对方接受。", 10f);
                return sent;
            };
            NetMenus.TradeResources = TradeResourceChoices;
            NetMenus.TradeCarriers = TradeCarrierChoices;
            NetMenus.TradeStock = delegate(string resource)
            {
                if (!_hosting)
                {
                    // Native UI mirroring does not populate a guest-side private treasury.
                    // Only the current seat's latest host reading can price a proposal.
                    float amount;
                    return _guestStockOwner == _mySeat && _guestStock != null && !string.IsNullOrEmpty(resource)
                        && _guestStock.TryGetValue(NetTreasury.CanonicalId(resource), out amount)
                        && amount >= 0f ? (float?)amount : null;
                }
                string keep = NetTreasury.CurrentOwner;
                try { NetTreasury.Enter(_mySeat); float quantity; return NetTreasury.TryGet(resource, out quantity) ? (float?)quantity : null; }
                finally { NetTreasury.Enter(keep); }
            };
            NetMenus.TradeCapacity = delegate { return GameplayPresentation.TradeCapacity(_mySeat); };
            NetMenus.RecallConvoy = delegate
            {
                NetMessage cmd = NetCmd.EncRecallConvoy(NextId());
                if (!_hosting) { Issue(cmd); return; }
                string error = RunLocal(cmd);
                if (error != null) { Refuse(error, 8f); return; }
                PushNotice("车队已召回，正在返回出发方总部。", 8f);
            };
            NetMenus.Kick = delegate(string owner)
            {
                if (!_hosting) { Refuse("只有房主能踢人"); return; }
                if (NativeSaveBlocked()) { Refuse("房主正在存档，暂时不能修改房间成员"); return; }
                NetSession guest = NetRoom.SessionOf(owner);
                if (guest == null) { Refuse("这个人已经不在房间里了"); return; }
                string name = NetPeerRegistry.NameOf(owner);
                NetAdmin.NoteKick(owner, name);
                PushNotice("已移出：" + name, 6f);
                // Drop the seat first so the room does not keep a ghost entry while the
                // socket closes underneath it.
                NetRoom.Remove(owner);
                NetPeerRegistry.Leave(owner);
                guest.Disconnect("removed by host");
                BroadcastRoster();
                ModPackLog.Info("kicked " + owner);
            };
            NetMenus.RestoreLegacyColony = delegate
            {
                int generation = _roomGeneration;
                NetMenus.OpenRecovery(owner => ShowLegacyRecovery(owner, 0, generation));
            };
            NetMenus.Ban = delegate(string owner)
            {
                if (!_hosting) { Refuse("只有房主能封禁"); return; }
                NetSession guest = NetRoom.SessionOf(owner);
                string steamId = guest == null ? "" : guest.PeerSteamId;
                string name = NetPeerRegistry.NameOf(owner);
                string stored = NetAdmin.Ban(steamId, name);
                if (stored == null) { Refuse("没拿到可封禁的身份"); return; }
                NetAdmin.Save(AssetDir());
                PushNotice("已封禁：" + name + "（" + stored + "）", 8f);
                NetMenus.Kick(owner);
            };
            NetMenus.Unban = delegate(string key)
            {
                if (!_hosting) { Refuse("只有房主能管理封禁名单"); return; }
                NetAdmin.Unban(key);
                // Unban used to be memory-only: the entry came back after a restart.
                NetAdmin.Save(AssetDir());
            };

            // Bandwidth: player squads and anything near a standing base go out every
            // tick; a wave walking the far side of the map goes out every third tick.
            // 距离最近基地的平方距离，供 Important 与 Tier 共用一次循环。
            Func<UnitSample, float> nearestBase = delegate(UnitSample u)
            {
                float best = float.MaxValue;
                IReadOnlyList<NetBases.Base> bases = NetBases.All;
                for (int i = 0; i < bases.Count; i++)
                {
                    NetBases.Base b = bases[i];
                    if (b == null || !b.Alive) continue;
                    float dx = u.X - b.X;
                    float dz = u.Z - b.Z;
                    float d = dx * dx + dz * dz;
                    if (d < best) best = d;
                }
                return best;
            };
            _delta.Important = delegate(UnitSample u)
            {
                if (u.Kind == 0) return true;                 // a player's own squad
                return nearestBase(u) <= InterestRadius * InterestRadius;
            };
            // 三档：自己的小队/基地附近每 tick，600 米内每 2 tick，更远按帧预算降频。
            _delta.Tier = delegate(UnitSample u)
            {
                if (u.Kind == 0) return 0;
                float d2 = nearestBase(u);
                if (d2 <= InterestRadius * InterestRadius) return 0;
                return d2 <= MidInterestRadius * MidInterestRadius ? 1 : 2;
            };

            // Difficulty: waves grow with the number of seated players. The curve lives in
            // NetDifficulty so the balance can be argued with a test, not a guess.
            NetDifficulty.PerExtraPlayer = section.DifficultyPerPlayer;
            int difficultyHooks = NetDifficulty.Apply();

            // PvP: seats are hostile unless a truce says otherwise, and a squad parked
            // next to somebody else's base loots it once a game minute.
            NetPvp.Enabled = section.Pvp;
            NetPvp.Share = section.RaidShare;
            NetPvp.OnRaid = delegate(string raider, string victim, Dictionary<string, float> lootPair)
            {
                NetWar.Award(raider, 6);
                string loot = "";
                foreach (KeyValuePair<string, float> kv in lootPair)
                    if (loot.Length == 0) loot = NetRegions.Friendly(kv.Key) + " ×" + kv.Value.ToString("0");
                NetEvents.Emit(NetEvents.Raid, raider, victim, loot);
                string what = loot.Length > 0 ? loot : "一些物资";
                if (string.Equals(victim, _mySeat, StringComparison.Ordinal))
                    PushNotice("你的基地被 " + NetPeerRegistry.NameOf(raider) + " 抢走 " + what, 12f);
                else if (string.Equals(raider, _mySeat, StringComparison.Ordinal))
                    PushNotice("抢到 " + what + "（来自 " + NetPeerRegistry.NameOf(victim) + "）", 10f);
            };
            // Where PvP asks "who is standing where": a live scan on the host, the
            // mirrored handle table on a guest.
            NetPvp.Snapshot = delegate
            {
                return _hosting ? NetGroups.Collect(true) : NetGroups.Mirror();
            };
            NetWar.Snapshot = NetPvp.Snapshot;
            NetEvents.Broadcast = delegate(NetMessage m)
            {
                if (_hosting) NetRoom.Broadcast(m);
            };
            NetWar.OnCapture = delegate(string key, string newOwner, string oldOwner, NetWar.CaptureTarget targetKind)
            {
                bool headquarters = targetKind == NetWar.CaptureTarget.Headquarters;
                string targetName = headquarters ? "总部" : "建筑";
                NetEvents.Emit(headquarters ? NetEvents.Capture : NetEvents.BuildingCapture, newOwner, oldOwner, "");
                if (string.Equals(newOwner, _mySeat, StringComparison.Ordinal))
                    PushNotice("你占领了 " + NetPeerRegistry.NameOf(oldOwner) + " 的" + targetName, 12f);
                else if (string.Equals(oldOwner, _mySeat, StringComparison.Ordinal))
                    PushNotice("你的" + targetName + "被 " + NetPeerRegistry.NameOf(newOwner)
                               + " 占领了。" + (headquarters && NetBases.Of(oldOwner) == null
                                   ? "请重新认领总部。" : ""), 20f);
                else
                    PushNotice(NetPeerRegistry.NameOf(newOwner) + " 占领了 "
                               + NetPeerRegistry.NameOf(oldOwner) + " 的" + targetName, 10f);
                BroadcastRoster();
            };
            NetWar.OnScore = delegate(string owner, int points) { };
            // 结局交给原版：NetBasesPatches 已经把「HQ 失守」放宽成「最后一个基地失守」，
            // 全灭/饥饿/暗杀也都由 GameOverController 自己走。这里不再自造胜利条件，
            // 持续战绩在概览中查看，结束后提供完整结算。
            NetEnding.Install();
            NetMenus.EndingLine = delegate { return NetEnding.Line(); };
            // The native notice closes through its own confirmation button.
            NetMenus.ShowEnding = delegate { ToggleEnding(); };
            NetObjective.OnComplete = delegate(NetObjective.State state)
            {
                string notice = NetObjective.CompletionNotice(state);
                NetEvents.Emit(NetEvents.OrderComplete, "", "",
                               NetObjective.CompletionDetail(state));
                PushNotice(notice, 12f);
            };
            NetObjective.OnContribute = delegate(string owner, float amount) { };
            BindTradeConsent();
            // Convoys read the same view and drive squads through the same native move.
            NetTrade.Snapshot = delegate
            {
                return _hosting ? NetGroups.Collect(true) : NetGroups.Mirror();
            };
            NetTrade.OrderMove = delegate(int handle, float tx, float tz)
            {
                if (_hosting)
                {
                    NetMessage cmd = NetCmd.EncSquadMove(handle, tx, tz, NextId());
                    string owner = NetCoop.OwnerOfSquad(handle);
                    if (string.IsNullOrEmpty(owner)) throw new InvalidOperationException("运输小队的归属尚未就绪");
                    string error = RunLocal(cmd, owner);
                    if (error != null) throw new InvalidOperationException(error);
                }
                else Issue(NetCmd.EncSquadMove(handle, tx, tz, NextId()));
            };
            NetTrade.OnEvent = delegate(string kind, NetTrade.Convoy c)
            {
                string raider = string.IsNullOrEmpty(c.Besieger)
                    ? "尸群" : NetPeerRegistry.NameOf(c.Besieger);
                string where = "(" + (int)c.AtX + ", " + (int)c.AtZ + ")";
                if (kind == "sent")
                {
                    NetEvents.Emit(NetEvents.ConvoySent, c.Owner, c.Target, "在途");
                    SendTradeFeedback(c.Owner, NetPeerRegistry.NameOf(c.Target) + " 已接受贸易，车队已出发。");
                }
                else if (kind == "recalled" || kind == "refundblocked")
                {
                    string text = kind == "recalled"
                        ? "贸易未能完成，剩余货物正返回出发方总部。"
                        : "贸易退款尚未入库，交易已停止。可在贸易页点击「召回车队」重试退款。";
                    SendTradeFeedback(c.Owner, text); SendTradeFeedback(c.Target, text);
                }
                else if (kind == "siege")
                {
                    // 围困不是结算，是通知：全房都知道哪条路上有人堵着，
                    // 自己人能赶过去把人打散，货就保住了。
                    NetEvents.Emit(NetEvents.Besiege, c.Owner, c.Besieger,
                        NetPeerRegistry.NameOf(c.Owner) + " 的车队被 " + raider
                        + " 堵在 " + where);
                    if (string.Equals(c.Owner, _mySeat, StringComparison.Ordinal))
                        PushNotice("你的车队被 " + raider + " 堵在 " + where
                                   + "：把一队人带过去就能救下来", 12f);
                    else if (string.Equals(c.Target, _mySeat, StringComparison.Ordinal))
                        PushNotice(NetPeerRegistry.NameOf(c.Owner)
                                   + " 的车队在你附近被堵了，去接应一下", 10f);
                }
                else if (kind == "lifted")
                {
                    if (string.Equals(c.Owner, _mySeat, StringComparison.Ordinal))
                        PushNotice("围堵的人散了，车队继续赶路", 8f);
                }
                else if (kind == "rescued")
                {
                    NetEvents.Emit(NetEvents.Rescued, c.Owner, c.Besieger,
                        NetPeerRegistry.NameOf(c.Owner) + " 的车队赶走了 " + raider
                        + "，货一件没少");
                    if (string.Equals(c.Owner, _mySeat, StringComparison.Ordinal))
                        PushNotice("车队保住了：货一件没少", 10f);
                    else if (string.Equals(c.Target, _mySeat, StringComparison.Ordinal))
                        PushNotice(NetPeerRegistry.NameOf(c.Owner) + " 的车队保住了", 8f);
                }
                else if (kind == "raided")
                    NetEvents.Emit(NetEvents.Ambush, c.RaiderOwner, c.Owner,
                                   c.EscortGuard ? "护卫顶住了，只丢了一成" : "损失约三成物资");
                else if (kind == "delivered" || kind == "returned")
                    NetEvents.Emit(NetEvents.ConvoyDelivered, c.Owner, c.Target,
                                   kind == "returned" ? "回程带货" : "货已送到");
                if (kind == "raided" || kind == "lost")
                {
                    if (string.Equals(c.Owner, _mySeat, StringComparison.Ordinal))
                        PushNotice(kind == "lost"
                            ? "车队被劫了：货全没了"
                            : (c.EscortGuard ? "车队被劫：护卫在场，只丢了一成"
                                             : "车队被袭击：丢了大约三成货"), 10f);
                    else if (string.Equals(c.Target, _mySeat, StringComparison.Ordinal)
                             && kind == "lost")
                        PushNotice(NetPeerRegistry.NameOf(c.Owner) + " 的货车没能到你这里", 8f);
                }
                else if (kind == "deal" || kind == "delivered")
                {
                    SendTradeFeedback(c.Owner, kind == "deal" ? "货送到了，对方付了回程货。" : "货物已送达对方总部。");
                    SendTradeFeedback(c.Target, "收到 " + NetPeerRegistry.NameOf(c.Owner) + " 送来的一车货。");
                }
                else if (kind == "returned")
                    SendTradeFeedback(c.Owner, "车队已返回，所载物资已入库。");
            };
            // Where PvP asks "who is standing where": a live scan on the host, the
            // mirrored handle table on a guest.
            NetPvp.Snapshot = delegate
            {
                return _hosting ? NetGroups.Collect(true) : NetGroups.Mirror();
            };
            int pvpHooks = NetPvp.Apply();
            int viewHooks = NetPlayerView.Apply(delegate { return _mySeat; }, delegate { return SessionActive; });
            NetVision.Apply(delegate { return _mySeat; }, delegate { return SessionActive || _guestReadySent || _guestRecovery; }, delegate { return _hosting; });
            NetVision.SendRevealBaseline = SendRevealedGroups;
            NetVision.SendRevealStructuresBaseline = SendRevealedStructures;

            int pickHooks = NetPick.Apply();
            int menuHooks = NetMenus.Apply();
            ModPackLog.Info("multiplayer layer " + (_applied ? "bound" : "skipped: world types missing")
                            + " | port=" + section.Port
                            + " | purse=" + (NetTreasury.Native ? "native" : NetTreasury.Unavailable)
                            + " | catalogue=" + NetCatalogue.Count
                            + " | sites=" + (NetBuild.Bound ? "native" : NetBuild.Unavailable)
                            + " | menu=" + (NetNative.Bound
                                ? NetNative.HookCount + " hooks"
                                : NetNative.Unavailable)
                            + " | bases=" + baseHooks + " hooks"
                            + " | recruit=" + recruitHooks + " hooks"
                            + " | orders=" + orderHooks + " hooks"
                            + " | pick=" + pickHooks + " hooks"
                            + " | pausemenu=" + (NetMenus.Installed ? "button" : "pending")
                            + " | difficulty=" + difficultyHooks + " hooks"
                            + " | pvp=" + pvpHooks + " hooks"
                            + " | player-view=" + viewHooks + " hooks"
                            + (NetPvp.Enabled ? "" : " (off)"));
            return _applied ? 1 : 0;
        }

        public static void RemoveAll()
        {
            RemoveNetworkHooks(false);
        }

        internal static void RemoveAllForShutdown()
        {
            var cleanupWait = new System.Diagnostics.Stopwatch();
            cleanupWait.Start();
            try { RemoveNetworkHooks(false, "game ended", true); }
            catch (Exception e)
            {
                ModPackLog.Warn("shutdown network cleanup failed: " + e.GetType().Name
                                + ": " + e.Message);
                CloseSessionTransport(true, true);
            }
            finally
            {
                ClosePostedWork();
                CloseLobbyWorkGate();
                int remaining = RemainingShutdownWait(cleanupWait);
                WaitForLobbyRelease(remaining);
                remaining = RemainingShutdownWait(cleanupWait);
                NetLobby.WaitForBackgroundReleases(remaining);
                NetLobby.CancelBackgroundReleases();
                NetLobby.WaitForBackgroundReleases(
                    Math.Min(250, RemainingShutdownWait(cleanupWait)));
            }
        }

        private static void RemoveNetworkHooks(bool preserveWorld, string leaveReason = "mod reloading",
                                               bool shutdown = false)
        {
            TryTransportCleanup("leave", delegate
            {
                Leave(leaveReason ?? "mod reloading", shutdown: shutdown);
            });
            TryTransportCleanup("discovery", NetDiscovery.Reset);
            // The game owns native popup dismissal; discard only our modal-state flags.
            _diagOpen = false;
            _endingOpen = false;
            // Drop borrowed font/sprite references on teardown. A saved UnityEngine.Object
            // is a C# non-null but engine-destroyed "fake null" after a scene change;
            // reusing it would skin new controls with dead assets.
            TryTransportCleanup("native skin", NativeSkin.Reset);
            TryTransportCleanup("native mount", NativeMount.Reset);
            NetRecruit.OwnerOf = null;
            NetRecruit.OnSquadReady = null;
            NetRecruit.GuestMode = null;
            NetRecruit.CanSend = null;
            NetRecruit.SendRecruit = null;
            NetRecruit.SendRecruitEx = null;
            NetRecruit.MySeat = null;
            NetPvp.OnRaid = null;
            NetPvp.Snapshot = null;
            NetTrade.Snapshot = null;
            NetTrade.OrderMove = null;
            NetTrade.OnEvent = null;
            NetTradeConsent.OnChanged = null;
            TryTransportCleanup("trade consent", NetTradeConsent.Reset);
            NetTradeConsent.IsReady = null;
            TryTransportCleanup("trade protocol", NetTradeProtocol.Reset);
            if (!preserveWorld)
            {
                TryTransportCleanup("trade state", NetTrade.Reset);
                TryTransportCleanup("region state", NetRegions.Reset);
                TryTransportCleanup("objective state", NetObjective.Reset);
                TryTransportCleanup("war state", NetWar.Reset);
                TryTransportCleanup("event state", NetEvents.Reset);
            }
            NetEvents.Broadcast = null;
            TryTransportCleanup("ending hooks", NetEnding.Uninstall);
            NetMenus.EndingLine = null;
            NetMenus.ShowEnding = null;
            _warClock = -1f;
            _eventClock = -1f;
            TryTransportCleanup("pvp hooks", NetPvp.RemoveAll);
            TryTransportCleanup("player view", NetPlayerView.RemoveAll);
            TryTransportCleanup("vision hooks", NetVision.RemoveAll);
            NetVision.SendRevealBaseline = null;
            NetVision.SendRevealStructuresBaseline = null;
            TryTransportCleanup("pvp state", NetPvp.Reset);
            TryTransportCleanup("difficulty hooks", NetDifficulty.RemoveAll);
            NetRecruit.Notify = null;
            TryTransportCleanup("recruit hooks", NetRecruit.RemoveAll);
            NetOrders.GuestMode = null;
            NetOrders.Active = null;
            NetOrders.CanSend = null;
            NetOrders.CanControl = null;
            NetOrders.HandleOf = null;
            NetOrders.SendRename = null;
            NetOrders.SendMove = null;
            NetOrders.SendGround = null;
            NetOrders.Say = null;
            TryTransportCleanup("order hooks", NetOrders.RemoveAll);
            TryTransportCleanup("structure order hooks", NetStructureOrders.RemoveAll);
            TryTransportCleanup("work order hooks", NetWorkOrders.RemoveAll);
            TryTransportCleanup("area work hooks", NetAreaWorks.RemoveAll);
            TryTransportCleanup("vehicle repair hooks", NetVehicleRepairs.RemoveAll);
            TryTransportCleanup("construction order hooks", NetConstructionOrders.RemoveAll);
            TryTransportCleanup("loot hooks", NetLoot.RemoveAll);
            TryTransportCleanup("power hooks", NetPower.RemoveAll);
            NetMenus.SessionActive = null;
            NetMenus.ConnectionPending = null;
            NetMenus.CommandsReady = null; NetMenus.CommandPending = null; NetMenus.ConnectionStage = null;
            NetMenus.SubmitTrade = null; NetMenus.TradeResources = NetMenus.TradeCarriers = null;
            NetMenus.TradeStock = null; NetMenus.TradeCapacity = null;
            NetMenus.RunSelfTest = null;
            NetMenus.StatusLine = null;
            NetMenus.IdentityCode = null;
            NetMenus.ShowDiag = null;
            NetMenus.TideUp = null;
            NetMenus.TideDown = null;
            NetMenus.Kick = null;
            NetMenus.Ban = null;
            NetMenus.RestoreLegacyColony = null;
            NetMenus.Unban = null;
            NetMenus.SetTruceWith = null;
            NetMenus.OfferAlliance = null;
            NetMenus.AcceptAlliance = null;
            NetMenus.LeaveAlliance = null;
            NetMenus.SelectTradeTarget = null;
            NetMenus.TradeTarget = null;
            NetMenus.RecallConvoy = null;
            NetMenus.NetWarSiegeLine = null;
            NetMenus.TradeStatus = null;
            NetMenus.TradeOffers = null;
            NetMenus.AnswerTrade = null;
            NetMenus.ChatHistory = null;
            NetMenus.SendChat = null;
            NetMenus.ContributeObjective = null;
            NetMenus.ObjectiveLine = null;
            NetMenus.MilestoneLine = null;
            NetMenus.RoomCode = null;
            NetMenus.CopyRoomCode = null;
            NetMenus.ScoreLine = null;
            NetMenus.GiftFood = null;
            NetMenus.GiftAmmo = null;
            NetMenus.ClaimBase = null;
            NetMenus.Leave = null;
            TryTransportCleanup("menu hooks", NetMenus.RemoveAll);
            NetSelfTest.OnCompleted = null;
            TryTransportCleanup("self test", NetSelfTest.Cancel);
            TryTransportCleanup("pick hooks", NetPick.RemoveAll);
            TryTransportCleanup("headquarters hooks", NetHeadquarters.RemoveAll);
            TryTransportCleanup("economy hooks", NetEconomy.RemoveAll);
            TryTransportCleanup("population hooks", NetPopulation.RemoveAll);
            TryTransportCleanup("clock input", NetClock.RemoveInput);
            SteamP2P.AcceptIncoming = null;
            NetBasesPatches.Active = null;
            NetBasesPatches.StructureOf = null;
            NetBasesPatches.CurrentDay = null;
            TryTransportCleanup("base hooks", NetBasesPatches.RemoveAll);
            if (!preserveWorld) TryTransportCleanup("base state", NetBases.Reset);
            TryTransportCleanup("chat state", NetChat.Reset);
            TryTransportCleanup("coop save hooks", NetCoop.Disarm);
            NetBuild.BuilderSource = null;
            if (!preserveWorld) TryTransportCleanup("build hooks", NetBuild.Unbind);
            TryTransportCleanup("sync hooks", NetSync.Unbind);
            if (!preserveWorld) TryTransportCleanup("adopt hooks", NetAdopt.Unbind);
            TryTransportCleanup("clock hooks", NetClock.Unbind);
            TryTransportCleanup("unit hooks", NetUnits.Unbind);
            TryTransportCleanup("combat hooks", NetCombat.Unbind);
            TryTransportCleanup("group hooks", NetGroups.Unbind);
            NetHorde.OnWaveSpawned = null;
            TryTransportCleanup("horde hooks", NetHorde.Uninstall);
            TryTransportCleanup("horde state", NetHorde.Reset);
            TryTransportCleanup("native hooks", NetNative.Unbind);
            NetInputGuard.Restricted = null;
            NetInputGuard.CanSend = null;
            TryTransportCleanup("prediction state", NetPredict.Reset);
            TryTransportCleanup("building retries", ResetBuildingRetries);
            _lastSnapshot = null;
            _baseSnapshot = null;
            _syncSeeded = false;
            _carriedOps.Clear();
            _syncClock = 0f;
            _combatClock = 0f;
            _slowClock = 0f;
            _lastSlowByOwner.Clear();
            _lastSlowFullByOwner.Clear();
            TryTransportCleanup("labor hooks", NetLabor.Unbind);
            TryTransportCleanup("catalogue", NetCatalogue.Unload);
            // Native workers and structures still hold these exact purse/work
            // instances while networking is off. The world boundary owns disposal.
            if (!preserveWorld) TryTransportCleanup("treasury", NetTreasury.Unbind);
            TryTransportCleanup("host hooks", NetHost.Unbind);
            TryTransportCleanup("world hooks", NetWorld.Unbind);
            if (!preserveWorld) TryTransportCleanup("pact state", NetPact.Reset);
            TryTransportCleanup("network view", NetView.Reset);
            TryTransportCleanup("network HUD", delegate { ModPackHud.SetNetLine(""); });
            _s = null;
            _applied = false;
            ClosePostedWork();
            CloseLobbyWorkGate();
            if (!shutdown) NetLobby.CloseBackgroundReleases();
        }

        // ------------------------------------------------------ keybinds

        // No keybinds. The net layer used to hold Alt+O/I/K/M/J/B/N/A/E/H/F/C/T/G/R/X;
        // every one of them is gone. Orders start from the game's own UI (ground clicks,
        // the building menu, the barracks button) and session commands from the 联机 entry
        // in the pause menu. Keeping this comment is deliberate: it is the contract that
        // stops a hotkey from growing back.

        // ----------------------------------------------------------- tick

        // Work handed over from a socket read thread. Unity objects may only be touched
        // on the main thread; the old code ran the whole peer-left cleanup (registry,
        // bases, roster, even Leave) inline on the reader thread.
        private static readonly Queue<Action> _mainThreadWork = new Queue<Action>();
        private static readonly object MainThreadWorkGate = new object();
        private static bool _postedWorkOpen = true;
        private static int _postedWorkActive;
        private const int PostedWorkShutdownWaitMs = 500;
        [ThreadStatic] private static bool _runningPostedWork;

        /// <summary>Queue work to run on the next main-thread tick. Safe from any thread.</summary>
        public static void Post(Action work)
        {
            if (work == null) return;
            lock (MainThreadWorkGate)
                if (_postedWorkOpen) _mainThreadWork.Enqueue(work);
        }

        private static void OpenPostedWork()
        {
            lock (MainThreadWorkGate)
            {
                _mainThreadWork.Clear();
                _postedWorkOpen = true;
            }
        }

        private static void ClosePostedWork()
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            lock (MainThreadWorkGate)
            {
                _postedWorkOpen = false;
                _mainThreadWork.Clear();
                if (!_runningPostedWork)
                {
                    while (_postedWorkActive > 0)
                    {
                        int remaining = PostedWorkShutdownWaitMs - (int)elapsed.ElapsedMilliseconds;
                        if (remaining <= 0) break;
                        Monitor.Wait(MainThreadWorkGate, remaining);
                    }
                }
            }
        }

        /// <summary>Begin on the main thread; the returned completion may run on any thread.</summary>
        internal static Action BeginHostSaveNotice()
        {
            if (!_hosting) return null;
            int generation = _roomGeneration;
            if (_nativeSavesInProgress++ == 0) NetRoom.Broadcast(NetSession.EncSaveNotice(true));
            int completed = 0;
            return delegate
            {
                if (System.Threading.Interlocked.Exchange(ref completed, 1) != 0) return;
                Post(delegate
                {
                    if (!_hosting || generation != _roomGeneration || _nativeSavesInProgress <= 0) return;
                    if (--_nativeSavesInProgress == 0) NetRoom.Broadcast(NetSession.EncSaveNotice(false));
                });
            };
        }

        private static float _decoyHintAt = -1f;
        private static bool _decoyHinted;

        /// <summary>
        /// One-shot hint for the decoy verb. It used to say "Alt+D", then pointed at a
        /// self-drawn HUD button that no longer exists. It now names the official
        /// Keep the native squad panel as the first path so the hint matches the current player flow.
        /// </summary>
        private static void DecoyHintTick()
        {
            try
            {
                if (!DecoyPatches.Applied) return;
                float now = UnityEngine.Time.unscaledTime;
                if (!_decoyHinted)
                {
                    if (GameBridge.Day < 2) return;      // give them time to train a squad
                    _decoyHinted = true;
                    _decoyHintAt = now + 45f;
                    ModPackHud.SetDecoyLine("选中小队后，在小队面板点击诱饵并在地图上放置");
                    return;
                }
                if (DecoyControl.Active) { _decoyHintAt = -1f; return; }
                if (_decoyHintAt > 0f && now > _decoyHintAt)
                {
                    _decoyHintAt = -1f;
                    ModPackHud.SetDecoyLine("");
                }
            }
            catch (Exception) { }
        }

        private static void DrainMainThreadWork()
        {
            int n = 0;
            while (n++ < 32)
            {
                Action work;
                lock (MainThreadWorkGate)
                {
                    if (!_postedWorkOpen || _mainThreadWork.Count == 0) return;
                    work = _mainThreadWork.Dequeue();
                    _postedWorkActive++;
                }
                bool outer = _runningPostedWork;
                _runningPostedWork = true;
                try { work(); }
                catch (Exception e) { ModPackLog.Warn("posted work failed: " + e.Message); }
                finally
                {
                    _runningPostedWork = outer;
                    lock (MainThreadWorkGate)
                    {
                        _postedWorkActive--;
                        if (_postedWorkActive == 0) Monitor.PulseAll(MainThreadWorkGate);
                    }
                }
            }
        }

        private const float PerfReportSeconds = 30f;
        private static float _perfReportClock;

        /// <summary>
        /// A subsystem threw. The rest of the frame still runs, so one broken reader cannot
        /// silently stop every other sync path for the rest of the session.
        /// </summary>
        private static void NoteTickStage(string key, Exception e)
        {
            try { ModPackLog.Warn("net tick stage " + key + ": " + e.Message); }
            catch (Exception) { }
        }

        /// <summary>Run one tick stage; a throw inside it is reported, not propagated.</summary>
        private static void Guard(string key, Action body)
        {
            try { body(); }
            catch (Exception e) { NoteTickStage(key, e); }
        }

        public static void Tick()
        {
            DrainMainThreadWork();
            TrackCoopSaveSession();
            // Steam packets must be drained every frame in both roles: the links time out
            // and measure RTT here, and the host turns unknown senders into pending links.
            SteamP2P.Pump();
            DecoyHintTick();
            // UI keeps ticking even when the world is not bound: the self-check page and
            // the coop panel are exactly what a player opens when something is wrong, so
            // freezing them behind the _applied gate defeated their purpose.
            MenuInject.TickRooms(Time.unscaledDeltaTime);
            MenuInject.TickInput();
            MenuInject.TickPlace();
            NetMenus.Tick(Time.unscaledDeltaTime);
            NetSelfTest.Tick(Time.unscaledDeltaTime);
            if (!_applied || _s == null)
            {
                if (_pendingSession != null)
                {
                    CancelPendingSession();
                    NetMenuConfig.ClearLobbySelection();
                    ModPackHud.SetNetLine("");
                    ShowJoinFailure("联机模块未能启动，请检查游戏与 Mod 版本后重试。");
                }
                return;
            }
            // Half a minute apart, and only inside a room: a single player never uploads a
            // sync cost report, and the sample itself is a few microseconds of sorting.
            if (SessionActive && NetCadence.Due(ref _perfReportClock, Time.unscaledDeltaTime, PerfReportSeconds))
                NetPerf.ReportToTelemetry(_hosting ? "host" : "guest");
            try { TickInner(); }
            catch (Exception e) { ModPackLog.Warn("net tick: " + e.Message); }
        }

        private static bool CanAcceptHostSession()
        {
            int live = 0, handshaking = 0;
            for (int i = 0; i < _hostSessions.Count; i++)
            {
                NetPhase phase = _hostSessions[i].Phase;
                if (phase == NetPhase.Idle || phase == NetPhase.Dropped) continue;
                live++;
                if (phase != NetPhase.Active) handshaking++;
            }
            return handshaking < NetPeerRegistry.MaxPeers
                && live < NetPeerRegistry.MaxPeers - 1 + NetPeerRegistry.MaxPeers;
        }

        private static bool TrackHostSession(NetSession session)
        {
            if (!CanAcceptHostSession())
            { session.RefuseAdmission("room connection limit"); return false; }
            // Dropped connections still own their seat until the posted HandlePeerLeft runs.
            _hostSessions.Add(session);
            if (_session == null) _session = session;
            return true;
        }

        private static int SnapshotHostSessions()
        {
            int count = _hostSessions.Count;
            if (count > _hostSessionSnapshot.Length)
                Array.Resize(ref _hostSessionSnapshot, Math.Max(count, _hostSessionSnapshot.Length * 2));
            _hostSessions.CopyTo(_hostSessionSnapshot, 0);
            return count;
        }

        private static void PumpSessions(float dt)
        {
            if (!_hosting)
            {
                if (_session != null) _session.Tick(dt);
                return;
            }
            int count = SnapshotHostSessions();
            for (int i = 0; i < count; i++)
            {
                NetSession session = _hostSessionSnapshot[i];
                if (session.Phase == NetPhase.Idle)
                {
                    _hostSessions.Remove(session);
                    if (ReferenceEquals(_session, session)) _session = null;
                    continue;
                }
                session.Tick(dt);
            }
            if (_session == null)
                for (int i = 0; i < _hostSessions.Count; i++)
                    if (_hostSessions[i].Phase != NetPhase.Dropped)
                    { _session = _hostSessions[i]; break; }
            Array.Clear(_hostSessionSnapshot, _hostSessions.Count,
                _hostSessionSnapshot.Length - _hostSessions.Count);
        }

        private static int _runnerInputFrame = -1;

        public static void BeforeSimulation()
        {
            if (_session == null || !SessionActive) return;
            ModPackRunner.SafeTick("net-before-simulation", () =>
            {
                // Unity does not order these two Update methods. If the runner
                // went first, borrow late slots instead of opening another frame.
                if (TickInputPrefix(_runnerInputFrame != Time.frameCount, true)
                    && GuestCommandsReady && _session.CanApplySimulationClock)
                    NetClock.ApplyFreshSample();
            });
        }

        public static void AfterSimulationClock()
        {
            if (!_hosting || _session == null || NetRoom.Count == 0) return;
            ModPackRunner.SafeTick("net-after-clock", () =>
            {
                if (CanProcessInput()) BroadcastClock();
            });
        }

        internal static void TickEarlyInput()
        {
            _runnerInputFrame = Time.frameCount;
            TickInputPrefix(true);
        }
        internal static void TickLateInput() { TickInputPrefix(false); }

        private static bool CanProcessInput()
        {
            if (!_applied || _s == null || _session == null || _guestScenePending || _guestCityLoad != null
                || _nativeSavesInProgress != 0 || GameplayPersistence.NativeSaveInProgress
                || !GameStarted() || SceneSwitching() || GameplayPersistence.NativeLoadInProgress) return false;
            // Let the normal tick resolve pending disconnects and save transitions first.
            lock (MainThreadWorkGate)
                return _postedWorkOpen && _postedWorkActive == 0 && _mainThreadWork.Count == 0;
        }

        private static bool TickInputPrefix(bool early, bool simulation = false)
        {
            if (!CanProcessInput()) return false;
            if (early || !simulation) SteamP2P.PumpInput(early);
            NetBuild.BeginReplicaBatch();
            try
            {
                if (!_hosting) PumpInputPrefix(_session, early, simulation);
                else
                {
                    int count = SnapshotHostSessions();
                    for (int i = 0; i < count && _hosting; i++) PumpInputPrefix(_hostSessionSnapshot[i], early, simulation);
                }
            }
            finally { NetBuild.EndReplicaBatch(); }
            return true;
        }

        private static void PumpInputPrefix(NetSession session, bool early, bool simulation)
        {
            if (simulation) session?.PumpSimulationInput(early);
            else if (early) session?.PumpEarlyInput();
            else session?.PumpLateInput();
        }

        private static void ServiceReconnect()
        {
            if (!_reconnectAllowed || _hosting) return;
            if (_guestScenePending)
            {
                // The native loader cannot be cancelled. Reuse its verified scene once it finishes.
                if (Time.unscaledTime >= _guestSceneDeadline)
                {
                    _reconnectAllowed = false;
                    _retryRelayNext = false;
                    PushStatus("城市加载超时，已停止重连。请回主菜单重新加入。", 30f);
                }
                return;
            }
            if (_session != null)
            {
                if (!_session.Active || !_session.WorldSynchronized) return;
                _reconnectAllowed = false;
                _reconnectReason = "";
                ModPackHud.SetNetLine("");
                PushNotice("重连成功，继续", 6f);
                ModPackLog.Info("reconnect succeeded");
                Telemetry.Event("net", "reconnect.ok", delegate(Newtonsoft.Json.Linq.JObject f)
                {
                    f["tries"] = _reconnectTries;
                });
                return;
            }
            if (_reconnectTries >= MaxReconnectTries)
            {
                _reconnectAllowed = false;
                _retryRelayNext = false;
                ModPackHud.SetNetLine("");
                ModPackLog.Warn("reconnect gave up after " + _reconnectTries + " tries");
                if (!TryReturnToTitleLobby("重试后仍连不上房主。请确认房间仍开放，或用房主发来的中转码重试。"))
                {
                    PushNotice("重连失败了：网络可能不通，回主菜单再试一次", 12f);
                    if (!DecisionPanel.Active)
                        DecisionPanel.ShowMessage((_guestRecovery ? "重连未成功，原联机世界已暂停。请回主菜单重新加入；"
                            : "没有成功进入联机会话。请回主菜单重新加入；")
                            + "可改用房主提供的6位中转码重试。", "联机连接失败", "知道了", null);
                }
                NetLinkStat.Fail++;
            }
            else if (Time.unscaledTime >= _reconnectAt)
            {
                _reconnectTries++;
                ModPackHud.SetNetLine("断线了（" + _reconnectReason + "），正在重连 "
                                      + _reconnectTries + "/" + MaxReconnectTries + "…");
                _reconnectAt = Time.unscaledTime + 2f * (_reconnectTries + 1);
                ModPackLog.Info("reconnect attempt " + _reconnectTries);
                JoinRoom();
            }
        }

        private static void TickInner()
        {
            Guard("会话", delegate
            {
                TryPendingSession();
                ServiceHostBaseRegistration();
                ServiceAccepts();
                ServiceSteamAccepts();
                ServiceRelayHosts();
                LateBind(Time.unscaledDeltaTime);
            });

            NetPerf.Begin();
            try
            {
                NetBuild.BeginReplicaBatch();
                try { PumpSessions(Time.unscaledDeltaTime); }
                finally { NetBuild.EndReplicaBatch(); }
            }
            catch (Exception e) { NoteTickStage("收包", e); }
            finally { NetPerf.End("收包"); }
            Guard("载入", delegate { ServiceGuestCityLoad(); ExpirePendingOrders(); });
            NetPerf.Begin();
            try
            {
                NetView.Tick(Time.unscaledDeltaTime);
                NetPlayerView.Tick();
            }
            catch (Exception e) { NoteTickStage("视图", e); }
            finally { NetPerf.End("视图"); }
            NetPerf.Begin();
            try
            {
                NetVision.Tick(Time.unscaledDeltaTime);
            }
            catch (Exception e) { NoteTickStage("视野", e); }
            finally { NetPerf.End("视野"); }
            if (_hosting && NetVision.Active)
            {
                NetPerf.Begin();
                try
                {
                    NetAssetVision.Tick();
                }
                catch (Exception e) { NoteTickStage("资产视野", e); }
                finally { NetPerf.End("资产视野"); }
            }
            Guard("重连", ServiceReconnect);

            if (!SessionActive)
            {
                if (_guestRecovery) HoldGuestWorld();
                // A dropped link used to freeze the HUD on its last frame, so the player
                // still saw "联机中". Say plainly that the session ended, and why.
                if (!_reconnectAllowed && _detachedNotice.Length > 0)
                {
                    if (Time.unscaledTime > _detachedUntil) { _detachedNotice = ""; ModPackHud.SetNetLine(""); }
                    else ModPackHud.SetNetLine(_detachedNotice);
                }
                return;
            }
            _detachedNotice = "";

            if (_hosting && GameplayPersistence.NativeSaveInProgress)
            {
                BroadcastClock();
                ModPackHud.SetNetLine("房主正在存档，世界暂时停顿…");
                return;
            }

            if (_hosting)
            {
                NetPerf.Begin();
                try
                {
                    ExpireAwaySeats();
                    HostBroadcast(Time.unscaledDeltaTime);
                }
                catch (Exception e) { NoteTickStage("广播", e); }
                finally { NetPerf.End("广播"); }

                // World-level work runs once, no matter how many seats there are. It used
                // to sit inside the per-seat loop and only stayed single because the shared
                // clock happened to be reset by the first seat - an accident, not a design.
                NetPerf.Begin();
                try
                {
                    SyncBuildings(Time.unscaledDeltaTime);
                }
                catch (Exception e) { NoteTickStage("建筑同步", e); }
                finally { NetPerf.End("建筑同步"); }

                // One pass for the whole room. Each site and claim carries its owner, so the
                // tick no longer has to be run once per seat with the rest filtered out -
                // that was O(seats x rows) even after the filtering fix.
                NetLabor.BeginFrame();
                NetPerf.Begin();
                try
                {
                    List<int> finishedSites = NetBuild.Tick(Time.unscaledDeltaTime);
                    if (finishedSites.Count > 0) NetCoop.CompleteNative(finishedSites);
                    NetCoop.RetireNative(NetBuild.DrainRetired());
                }
                catch (Exception e) { NoteTickStage("工地", e); }
                finally { NetPerf.End("工地"); }

                // Declared outside the stage: the broadcast below still needs it when the
                // adoption pass itself throws.
                List<BuildingOp> adoptedAll = null;
                NetPerf.Begin();
                try
                {
                    adoptedAll = NetAdopt.Tick(Time.unscaledDeltaTime);
                }
                catch (Exception e) { NoteTickStage("接管", e); }
                finally { NetPerf.End("接管"); }

                // Job queues are per colony and usually empty; only pay the seat switch
                // when somebody is actually waiting on a job.
                Guard("全房作业", delegate
                {
                    if (NetCoop.HasPendingJobs)
                    {
                        List<string> seats = NetRoom.Owners;
                        for (int seat = 0; seat < seats.Count; seat++)
                        {
                            NetCoop.Enter(seats[seat]);
                            try { NetCoop.TickJobs(GameBridge.Now, CoopEnv()); }
                            finally { NetCoop.Exit(); }
                        }
                    }
                });
                if (adoptedAll != null && adoptedAll.Count > 0)
                    NetRoom.Broadcast(NetCmd.EncBuildings(adoptedAll));

                NetPerf.Begin();
                try
                {
                    NetBasesPatches.Watch();
                }
                catch (Exception e) { NoteTickStage("基地", e); }
                finally { NetPerf.End("基地"); }
                if (_rosterBaseRevision != NetBases.Revision
                    || _rosterOwnershipRevision != NetCoop.OwnershipRevision)
                {
                    NetPerf.Begin();
                    try
                    {
                        BroadcastRoster();
                    }
                    catch (Exception e) { NoteTickStage("名册", e); }
                    finally { NetPerf.End("名册"); }
                }
                NetPerf.Begin();
                try
                {
                    NetPvp.Tick(GameBridge.Now);
                }
                catch (Exception e) { NoteTickStage("掠夺", e); }
                finally { NetPerf.End("掠夺"); }
                NetPerf.Begin();
                try
                {
                    NetTradeConsent.Tick(Time.unscaledTime);
                    NetTrade.Tick(GameBridge.Now);
                }
                catch (Exception e) { NoteTickStage("车队", e); }
                finally { NetPerf.End("车队"); }
                NetPerf.Begin();
                try
                {
                    NetRegions.Tick(GameBridge.Day * 24 + GameBridge.Hour);
                }
                catch (Exception e) { NoteTickStage("辖区", e); }
                finally { NetPerf.End("辖区"); }
                NetPerf.Begin();
                try
                {
                    NetObjective.Tick(GameBridge.Day * 24 + GameBridge.Hour,
                                      NetPeerRegistry.ActiveCount);
                }
                catch (Exception e) { NoteTickStage("全房任务", e); }
                finally { NetPerf.End("全房任务"); }
                NetPerf.Begin();
                try
                {
                    // Capture pressure counts game seconds, not wall clock: pausing the game
                    // must pause a siege as well.
                    float warNow = GameBridge.Now;
                    float warDt = _warClock < 0f ? 0f : warNow - _warClock;
                    if (warDt < 0f) warDt = 0f;
                    _warClock = warNow;
                    NetWar.Tick(warDt);
                    NetEnding.Track(GameBridge.Day, NetObjective.Completed);
                    NetMessage report = NetEnding.PollReport(Time.unscaledDeltaTime);
                    if (report != null) NetRoom.Broadcast(report);
                    // 里程碑：撑过第 3/7/14/21 天，全房每人一份补给。房主判定并广播，
                    // 读档跨了多天就逐个补发（跳过任何一个都像是漏了）。
                    List<int> reachedMarks = NetMilestone.Tick(GameBridge.Day);
                    for (int mi = 0; mi < reachedMarks.Count; mi++)
                    {
                        int hitDay = reachedMarks[mi];
                        PayMilestone(NetMilestone.RewardFor(hitDay));
                        string markText = NetMilestone.NoticeText(hitDay);
                        NetEvents.Emit(NetEvents.Milestone, "", "", markText);
                        PushNotice(markText, 20f);
                    }
                    if (warNow - _eventClock >= 5f)
                    {
                        _eventClock = warNow;
                        IReadOnlyList<NetBases.Base> watched = NetBases.All;
                        for (int s = 0; s < watched.Count; s++)
                        {
                            NetBases.Base wb = watched[s];
                            if (wb == null || !wb.Alive) continue;
                            string by = NetWar.AttackerOn(wb.Key);
                            float p = NetWar.PressureOn(wb.Key);
                            if (string.IsNullOrEmpty(by) || p <= 0f) continue;
                            NetEvents.Emit(NetEvents.Siege, by, wb.Owner,
                                           p.ToString("0") + "/" + NetWar.CaptureSeconds.ToString("0") + " 秒");
                        }
                    }
                }
                catch (Exception e) { NoteTickStage("围攻", e); }
                finally { NetPerf.End("围攻"); }
                if (NetBases.All.Count > 0 && NetBases.AliveCount == 0)
                    ModPackLog.Warn("all bases lost");
                Guard("总部", NetHeadquarters.Tick);
            }
            else
            {
              Guard("客机", delegate
              {
                _sinceDelta += Time.unscaledDeltaTime;
                if (!_guestReadySent && _guestCityLoad == null && GameStarted() && !SceneSwitching()
                    && (_session.OfferedFingerprint == 0 || MapFingerprint() == _session.OfferedFingerprint))
                {
                    GameBridge.ClearResolveCache();
                    NetClock.Bind();
                    NetUnits.Unbind(); NetUnits.Bind();
                    NetGroups.Reset(); NetGroups.Bind(); NetHorde.Bind();
                    NetHorde.BeginBaseline();
                    NetBuild.BeginReplicaBaseline();
                    _session.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
                    _guestReadySent = true;
                    ModPackLog.Info("guest world ready | requesting authoritative baseline | clock=" + NetClock.Bound);
                }
                if (!_session.WorldSynchronized || !NetClock.Bound) HoldGuestWorld();
                else { NetFreeze.Thaw(); NetClock.Apply(); }
                NetPredict.Tick(Time.unscaledDeltaTime);
                NetHeadquarters.Tick();
                NetUnits.ApplyPending();
                NetGroups.ApplyPending();
                NetHorde.ApplyPending();
                NetStructureOrders.ApplyPending();
              });
            }

            Guard("辖区作业", NetAreaWorks.Tick);
            Guard("载具维修", NetVehicleRepairs.Tick);
            Guard("施工指令", NetConstructionOrders.Tick);
            if (_hosting) Guard("战利品", delegate { NetLoot.Tick(Time.unscaledTime); });
            Guard("电力", NetPower.Tick);
            if (NetView.HudRefreshDue(Time.unscaledDeltaTime)) Guard("HUD", RefreshHud);
        }

        /// <summary>
        /// Fire a queued GUI session request once the map is live. Called every frame from
        /// the DontDestroy runner so it survives the main-menu -> city scene change.
        /// </summary>
        private static float _pendingSince;
        private static bool _pendingWarned;

        private static void TryPendingSession()
        {
            if (_pendingSession == null) return;
            if (_pendingSession == "host" && !GameStarted()) return;
            if (_pendingSession == "host" && MapFingerprint() == 0)
            {
                // The city is not identifiable yet. Say so after ten seconds instead of
                // leaving the player staring at a panel that never changes.
                _pendingSince += Time.unscaledDeltaTime;
                if (!_pendingWarned && _pendingSince > 10f)
                {
                    _pendingWarned = true;
                    PushNotice("城市还没准备好，联机暂时开不了。等这一局加载完，或退回主菜单重进。", 20f);
                    ModPackHud.SetNetLine("联机等待中：城市未就绪");
                    ModPackLog.Warn("pending session stuck: city fingerprint is 0");
                }
                return;
            }
            string role = _pendingSession;
            _pendingSession = null;
            _pendingSince = 0f;
            _pendingWarned = false;
            if (role == "host") HostRoom();
            else if (role == "join")
            {
                // 玩家自己点「加入」：停掉后台重连循环，别让两条路径同时建会话。
                _reconnectAllowed = false;
                _reconnectReason = "";
                bool showProgress = NetMenus.PanelOpen;
                JoinRoom();
                if (showProgress && ConnectionPending && !NetMenus.PanelOpen) NetMenus.Open();
            }
        }

        private static float _rebindClock;

        /// <summary>
        /// Spines that need live objects (the purse configs, the catalogue singleton) come
        /// up later than bootstrap - the log from the first real launch showed
        /// "purse=configs unavailable, catalogue=0, sites=structure spine missing" because
        /// everything bound while the loading screen was still up. Retry quietly once a
        /// run is actually running, and log the change.
        /// </summary>
        private static void LateBind(float dt)
        {
            _rebindClock += dt;
            if (_rebindClock < 2f) return;
            _rebindClock = 0f;
            if (!GameStarted()) return;
            if (NetTreasury.Native && NetCatalogue.Count > 0
                && NetBuild.Bound && NetAdopt.Bound && NetLabor.Bound && NetClock.Bound) return;

            ModPackLog.Info("rebinding world spines: purse="
                            + (NetTreasury.Native ? "native" : NetTreasury.Unavailable)
                            + " | catalogue=" + NetCatalogue.Count
                            + " | sites=" + (NetBuild.Bound ? "native" : NetBuild.Unavailable));
            if (!NetTreasury.Native) NetTreasury.Bind();
            if (NetCatalogue.Count == 0) NetCatalogue.Load();
            if (!NetBuild.Bound) NetBuild.Bind();
            if (!NetAdopt.Bound) NetAdopt.Bind();
            if (!NetLabor.Bound) NetLabor.Bind();
            if (!NetClock.Bound) NetClock.Bind();
            ModPackLog.Info("rebound | purse="
                            + (NetTreasury.Native ? "native" : NetTreasury.Unavailable)
                            + " | catalogue=" + NetCatalogue.Count
                            + " | sites=" + (NetBuild.Bound ? "native" : NetBuild.Unavailable)
                            + " | menu=" + (NetNative.Installed
                                ? NetNative.HookCount + " hooks"
                                : NetNative.Unavailable));
        }

        internal static void ShowSelfTestResult()
        {
            NetSelfTest.Result result = NetSelfTest.LastResult;
            if (result == null || NetSelfTest.Running) return;
            int generation = _roomGeneration;
            string title = result.Passed ? "本机联机自检通过" : "本机联机自检未通过";
            Func<bool> current = delegate
            {
                return generation == _roomGeneration && !NetSelfTest.Running
                    && ReferenceEquals(NetSelfTest.LastResult, result);
            };
            bool shown = BoardPanel.Show(result.Summary, title, null, delegate
            {
                if (current()) PushNotice(title + "。详细报告暂未显示，可在房主管理中查看最近自检结果。", 8f);
            }, current);
            if (!shown) NetMenus.ActionFailed = true;
        }

        private static void ToggleDiag()
        {
            if (_diagOpen || _endingOpen || DecisionPanel.Active)
            {
                Refuse("先处理当前弹窗，再打开联机自检。", 8f);
                return;
            }
            _diagOpen = BoardPanel.Show(NetDiag.Page(_hosting), "联机自检",
                delegate { _diagOpen = false; });
            if (!_diagOpen)
                Refuse("官方弹窗不可用：联机自检已写入 IFZ.ModPack.log。", 12f);
        }

        /// <summary>Nth commanded band by snapshot order; 0 when none exist yet.</summary>
        private static ushort NextId()
        {
            do { if (++_cmdId == 0) ++_cmdId; } while (_pendingOrders.ContainsKey(_cmdId));
            return _cmdId;
        }

        // ---- self-check popup state (one snapshot per explicit open) ----
        private static bool _diagOpen;
        private static bool _endingOpen;

        private static void ToggleEnding()
        {
            if (_endingOpen || _diagOpen || DecisionPanel.Active)
            { Refuse("先处理当前弹窗，再打开战报。", 8f); return; }
            _endingOpen = BoardPanel.Show(NetEnding.Summary(), "本局战报",
                delegate { _endingOpen = false; });
            if (!_endingOpen) Refuse("官方弹窗不可用：战报已写入 IFZ.ModPack.log。", 12f);
        }

        /// <summary>The mod asset folder next to the save (AssetPath precedent).</summary>
        private static string AssetDir()
        {
            try { return System.IO.Path.Combine(
                Application.dataPath, "..", "IFZ.ModPack"); }
            catch (Exception) { return ""; }
        }

        private static object SaveHandlerValue(string name)
        {
            Type type = ReflectionUtil.FindType("SaveHandler")
                        ?? ReflectionUtil.FindType("Ifz.SaveHandler");
            if (type == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null) return property.GetValue(null, null);
            FieldInfo field = type.GetField(name, flags);
            return field == null ? null : field.GetValue(null);
        }

        private static void TrackCoopSaveSession()
        {
            if (!GameStarted())
            {
                if (_coopSaveSessionTracked && !GuestSceneLoading())
                {
                    // Initial connection and host-city loading also happen outside a
                    // running game. Only an observed live world ending closes a room.
                    Leave("game ended", true);
                    _pendingSession = null;
                }
                _coopSaveSessionTracked = false;
                _coopStartedNewGame = false;
                _coopInitialSaveId = "";
                return;
            }
            if (_coopSaveSessionTracked) return;
            string last = SaveHandlerValue("LastMapPlayed") as string ?? "";
            bool newGameNoSave = SaveHandlerValue("NewGameNoSave") is bool
                                 && (bool)SaveHandlerValue("NewGameNoSave");
            bool loadingSave = SaveHandlerValue("MarkedToLoadSave") is bool
                               && (bool)SaveHandlerValue("MarkedToLoadSave");
            _coopInitialSaveId = last;
            _coopStartedNewGame = newGameNoSave && !loadingSave;
            _coopSaveSessionTracked = true;
        }

        private static string CoopSaveDir()
        {
            // Leave may save after GameInitializer.Dispose has lowered GameStarted.
            // Keep this world's tracked identity until its room has been saved/closed.
            if (GameStarted()) TrackCoopSaveSession();
            if (!_coopSaveSessionTracked) return null;
            string saveId = SaveHandlerValue("LastMapPlayed") as string;
            bool newGameNoSave = SaveHandlerValue("NewGameNoSave") is bool
                                 && (bool)SaveHandlerValue("NewGameNoSave");
            try
            {
                string sidecarRoot = System.IO.Path.Combine(Application.persistentDataPath,
                    "IFZ.ModPack", "Saves");
                return NetCoop.ResolveSaveDirectory(sidecarRoot, saveId, newGameNoSave,
                    _coopInitialSaveId, _coopStartedNewGame);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Complete already-paid legacy jobs through native placement; squads
        /// spawn through the official SpawnSquadAt builder.
        /// </summary>
        private static CoopEnv CoopEnv()
        {
            return new CoopEnv
            {
                CreateBuilding = delegate(string draftId, string kind, float x, float z, float rotation, float scaleX)
                {
                    return NetWorld.CreateBuilding(draftId, kind, x, z, rotation, scaleX);
                },
                SpawnSquad = delegate(string draftName, float x, float z, int count)
                {
                    return NetWorld.SpawnSquad(draftName, x, z, count);
                }
            };
        }

        private static bool Issue(NetMessage cmd)
        { return IssueWithFeedback(cmd, CommandConfirmation(cmd)); }

        private static bool NativeSaveBlocked()
        { return GameplayPersistence.NativeSaveInProgress; }

        internal static bool HasPendingCommand(byte kind)
        {
            foreach (PendingOrder pending in _pendingOrders.Values) if (pending.Kind == kind) return true;
            return false;
        }

        private static bool IsMenuCommand(byte kind)
        {
            return kind == NetCmd.Trade || kind == NetCmd.TradeDecision || kind == NetCmd.Contribute
                || kind == NetCmd.Gift || kind == NetCmd.TruceSeat || kind == NetCmd.OfferAlliance
                || kind == NetCmd.AcceptAlliance || kind == NetCmd.LeaveAlliance || kind == NetCmd.RecallConvoy
                || kind == NetCmd.GameplayAction || kind == NetCmd.GameplayPlacement
                || kind == NetCmd.FactionDecision || kind == NetCmd.InspectPerson || kind == NetCmd.LootDiscard;
        }

        private static bool SameCommand(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 2; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private const string LoadingBeforeReconnect = "连接已中断，城市加载完成后自动重连。";

        internal static string ConnectionStageLine()
        {
            if (_hosting) return "房间已开放，等待其他玩家加入。";
            if (_guestRecovery && !_reconnectAllowed) return "连接已中断，当前世界已暂停。请回主菜单重新加入。";
            if (_guestScenePending && _reconnectAllowed) return LoadingBeforeReconnect;
            if (_session == null) return _reconnectAllowed ? "正在等待重连房主。" : "正在建立与房主的连接。";
            if (_session.Phase == NetPhase.Idle) return "正在查找并连接房主的中转线路。";
            if (_session.AwaitingRoomApproval) return "已找到房间，等待你确认房间信息。";
            string target = _session.SelectedAddress.Length > 0
                ? _session.SelectedAddress : _session.ConnectionTarget;
            if (_session.Phase == NetPhase.Linking)
                return target.Length > 0 ? "正在尝试房主地址 " + target + "。" : "正在建立连接。";
            if (_session.Phase == NetPhase.Handshaking)
                return "连接已建立，正在核对身份与版本" + (target.Length > 0 ? "（" + target + "）。" : "。");
            if (_session.Phase == NetPhase.Dropped) return "连接已断开。";
            if (_session.CityOffered && !_guestReadySent) return "身份已确认，正在加载房主的城市。";
            if (!_session.WorldSynchronized && _pendingBuildings.Count > 0)
                return "正在还原建筑，还剩 " + _pendingBuildings.Count + " 处。";
            if (!_session.WorldSynchronized) return "城市已加载，正在接收房主的初始世界状态。";
            if (NetHeadquarters.Pending) return "世界已同步，正在等待房主确认你的总部。";
            return NetBases.Of(_mySeat) == null ? "世界已同步，请选择并确认自己的总部。" : "总部已确认，已进入房间。";
        }

        private static List<NetMenus.ManagementChoice> TradeResourceChoices()
        {
            var ids = new HashSet<string>(NetTreasury.Resources, StringComparer.Ordinal);
            Type type = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
            if (type != null && type.IsEnum)
                foreach (string id in Enum.GetNames(type)) if (id.StartsWith("res_", StringComparison.Ordinal)) ids.Add(NetTreasury.CanonicalId(id));
            var keys = new List<string>(ids); keys.Sort(StringComparer.Ordinal);
            var choices = new List<NetMenus.ManagementChoice>();
            foreach (string key in keys) choices.Add(new NetMenus.ManagementChoice { Key = key, Label = NetRegions.Friendly(key) });
            return choices;
        }

        private static List<NetMenus.ManagementChoice> TradeCarrierChoices()
        {
            var choices = new List<NetMenus.ManagementChoice>();
            foreach (int handle in NetCoop.SquadsOf(_mySeat))
            {
                object group = _hosting ? NetHost.GroupByHandle(handle) : NetGroups.ByHandle(handle);
                if (!GameBridge.Alive(group)) continue;
                string name = GameplayPresentation.TargetName(group);
                bool busy = false;
                foreach (NetTrade.Convoy convoy in NetTrade.All) if (convoy.Handle == handle) { busy = true; break; }
                choices.Add(new NetMenus.ManagementChoice { Key = handle.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Label = name + (busy ? " · 运输中" : ""), Enabled = !busy });
            }
            return choices;
        }

        internal static bool RequestPersonDetails(string id)
        {
            if (!GuestCommandsReady || string.IsNullOrEmpty(id) || id.Length > 128) return false;
            ExpirePendingOrders();
            NetMessage command = NetCmd.EncInspectPerson(id, NextId());
            foreach (PendingOrder pending in _pendingOrders.Values)
                if (pending.Kind == NetCmd.InspectPerson && SameCommand(pending.Payload, command.Payload)) return true;
            return IssueWithFeedback(command, null, false);
        }

        internal static void SubmitGameplayAction(object group, byte action)
        {
            if (WorldAuthority)
            {
                string owner = SessionActive ? _mySeat : GameplayColonies.LocalOwner;
                string refusal = action == 2 ? GameplayPresentation.ExecuteRepair(owner) : GameplayPresentation.ExecuteSquad(owner, group, action);
                NetMenus.ActionFailed = refusal != null;
                return;
            }
            if (HasPendingCommand(NetCmd.GameplayAction)) { Refuse("这项操作正在等待房主确认。"); return; }
            int handle = action == 2 ? 0 : _hosting ? NetHost.HandleOf(group) : NetGroups.HandleOf(group);
            if (action != 2 && handle <= 0) { Refuse("小队身份尚未同步，请稍后重试。"); return; }
            IssueWithFeedback(NetCmd.EncGameplayAction(action, handle, NextId()), "基地操作已处理。", false);
        }

        internal static void SubmitGameplayPlacement(object group, byte action, Vector3 position)
        {
            if (action > 1 || !GameplayPlacementMap.Contains(position))
            { Refuse("放置位置无效或超出地图范围。"); return; }
            if (WorldAuthority)
            {
                Vector3 ground;
                if (!GameplayPlacementMap.TrySampleGroundForPlacement(position, out ground))
                { Refuse("无法读取地图地形高度，放置未执行。", 8f); return; }
                string owner = SessionActive ? _mySeat : GameplayColonies.LocalOwner;
                string refusal = GameplayPresentation.ExecuteSquadPlacement(owner, group, action, ground);
                NetMenus.ActionFailed = refusal != null;
                return;
            }
            if (HasPendingCommand(NetCmd.GameplayPlacement))
            { Refuse("地图放置命令正在等待房主确认。"); return; }
            int handle = _hosting ? NetHost.HandleOf(group) : NetGroups.HandleOf(group);
            if (handle <= 0) { Refuse("小队身份尚未同步，请稍后重试。"); return; }
            IssueWithFeedback(NetCmd.EncGameplayPlacement(action, handle, position, NextId()),
                "地图放置命令已提交。", false);
        }

        internal static void SubmitGameplayPlacementCancel(object group, byte action)
        {
            if (group == null || action > 1)
            {
                Refuse("没有可取消的放置任务。");
                return;
            }
            if (WorldAuthority)
            {
                string owner = SessionActive ? _mySeat : GameplayColonies.LocalOwner;
                string refusal = GameplayPresentation.CancelSquadPlacement(owner, group);
                NetMenus.ActionFailed = refusal != null;
                return;
            }
            if (HasPendingCommand(NetCmd.GameplayPlacement))
            {
                Refuse("地图放置命令正在等待房主确认，请稍候。");
                return;
            }
            int handle = _hosting ? NetHost.HandleOf(group) : NetGroups.HandleOf(group);
            if (handle <= 0)
            {
                Refuse("小队身份尚未同步，请稍后重试。");
                return;
            }
            IssueWithFeedback(NetCmd.EncGameplayPlacementCancel(handle, NextId()),
                "正在取消前往放置点。", false);
        }

        private static string CommandConfirmation(NetMessage cmd)
        {
            if (cmd == null || cmd.Payload == null || cmd.Payload.Length < 3) return null;
            var r = new NetReader(cmd.Payload); r.U16();
            switch (r.U8())
            {
                case NetCmd.Trade: return "贸易提案已发送，等待 " + NetPeerRegistry.NameOf(r.Text()) + " 接受";
                case NetCmd.TradeDecision:
                    r.Text();
                    byte tradeChoice = r.U8();
                    return tradeChoice == (byte)NetTradeConsent.Decision.Accept ? "已接受贸易，车队出发"
                        : tradeChoice == (byte)NetTradeConsent.Decision.Reject ? "已拒绝贸易" : "已撤回贸易提案";
                case NetCmd.RecallConvoy: return "车队已召回，正在返回出发方总部。";
                case NetCmd.Contribute: return "已捐 " + r.F32().ToString("0.##") + " 给全房任务。";
                case NetCmd.TruceSeat:
                    string who = NetPeerRegistry.NameOf(r.Text());
                    return r.Bool() ? "已与 " + who + " 停战。" : "已向 " + who + " 宣战。";
                case NetCmd.OfferAlliance: return "同盟邀请已送达，等待对方接受。";
                case NetCmd.AcceptAlliance: return "同盟已成立。";
                case NetCmd.LeaveAlliance: return "已退出同盟。";
                case NetCmd.SquadRecruit: return "兵营已接受训练请求，完成后小队归你。";
                case NetCmd.SquadAttack: return "攻击命令已接受。";
                case NetCmd.ClaimBase: return "总部已确认，正在同步你的基地。";
                case NetCmd.FactionDecision: return "已答复居民诉求。";
                case NetCmd.GameplayAction: return "基地操作已处理。";
                case NetCmd.GameplayPlacement: return "地图放置命令已提交。";
                case NetCmd.LootDiscard: return "丢弃请求已提交，等待房主同步库存。";
                case NetCmd.Gift: return NetRegions.Friendly(r.Text()) + "已送出。";
                default: return null;
            }
        }

        internal static void TrackGroundOrder(NetOrders.GroundMove move, object order)
        {
            PendingOrder pending;
            if (!_pendingOrders.TryGetValue(move.Request, out pending) || pending.Kind != NetCmd.SquadMove) return;
            pending.Move = NetGroups.BeginLocalMove(move.Handle, order, move.Queued);
            if (pending.Move != null && !pending.Move.Waiting) NetGroups.RememberTarget(move.Handle, move.X, move.Z);
        }

        private static void ExpirePendingOrders()
        {
            if (_pendingOrders.Count == 0) return;
            List<ushort> expired = null;
            bool visible = false;
            foreach (var item in _pendingOrders)
                if (Time.unscaledTime - item.Value.SentAt >= OrderAckTimeout)
                {
                    if (expired == null) expired = new List<ushort>();
                    expired.Add(item.Key); visible |= item.Value.Confirmation != null;
                }
            if (expired == null) return;
            foreach (ushort id in expired)
            {
                PendingOrder pending = _pendingOrders[id];
                _pendingOrders.Remove(id);
                NetGroups.ResolveLocalMove(pending.Move, false);
                if (!_hosting && _session != null) _session.ExpiredOrders++;
                if (pending.Kind == NetCmd.FactionDecision) NetGameplay.CommandResult(false);
                NetNative.OnAdoptResult(id, false);
                NetHeadquarters.OnResult(id, false, "尚未收到房主确认，请核对同步后的总部状态。");
            }
            if (visible) PushNotice("尚未收到房主的操作结果，请核对同步后的状态；不要重复提交扣费操作。", 12f);
        }

        private static bool IssueWithFeedback(NetMessage cmd, string confirmation, bool predict = true)
        {
            if (cmd == null || cmd.Type != NetMsg.Command || cmd.Payload == null || cmd.Payload.Length < 3) return false;
            if (_hosting)
            {
                if (NativeSaveBlocked()) { Refuse("房主正在存档，暂时不能改变世界状态"); return false; }
                string error = RunLocal(cmd);
                if (!string.IsNullOrEmpty(error)) { Refuse(error); return false; }
                return true;
            }
            if (!GuestCommandsReady)
            {
                Refuse(_guestRecovery ? "连接已中断，原联机世界已暂停，请等待重连或重新加入。"
                    : "世界尚未同步完成，操作没有发出，请稍等。", 8f);
                return false;
            }
            ExpirePendingOrders();
            ushort request = new NetReader(cmd.Payload).U16();
            byte commandKind = NetCmd.KindOf(cmd.Payload);
            foreach (PendingOrder pending in _pendingOrders.Values)
                if (IsMenuCommand(commandKind) && SameCommand(pending.Payload, cmd.Payload))
                { Refuse("这项操作已提交，正在等待房主确认。", 8f); return false; }
            if (request == 0 || _pendingOrders.ContainsKey(request) || _pendingOrders.Count >= MaxPendingOrders)
            { Refuse("尚有操作等待房主处理，请稍后再试。"); return false; }
            _pendingOrders.Add(request, new PendingOrder
                { Confirmation = confirmation, SentAt = Time.unscaledTime, StartedAt = System.Diagnostics.Stopwatch.GetTimestamp(),
                    Kind = commandKind, Payload = (byte[])cmd.Payload.Clone() });
            // act here first when the order only moves our own troops: waiting a round
            // trip for your own soldiers to start walking is pure loss, and the host
            // receives the very same order and stays the arbiter.
            if (predict) TryLocalOrder(cmd);
            try { _session.SendCommand(cmd); }
            catch (Exception) when (commandKind == NetCmd.SquadMove)
            {
                PendingOrder pending;
                if (_pendingOrders.TryGetValue(request, out pending))
                {
                    _pendingOrders.Remove(request);
                    NetGroups.ResolveLocalMove(pending.Move, false);
                }
                throw;
            }
            if (confirmation != null) PushNotice("请求已发送，等待房主确认。", 8f);
            return true;
        }

        /// <summary>
        /// Carry out an order on this machine before it goes to the host - only for the
        /// commands that are safe to run twice (see NetCmd.IsLocalSafe). Everything that
        /// decides life, death, money or ownership is deliberately not applied here.
        /// </summary>
        public static void TryLocalOrder(NetMessage cmd)
        {
            if (_hosting || cmd == null) return;
            if (!NetCmd.IsLocalSafe(NetCmd.KindOf(cmd.Payload))) return;
            try
            {
                int handle;
                float mx, mz;
                bool moving = NetCmd.PeekMove(cmd.Payload, out handle, out mx, out mz);
                object queue = moving ? GameBridge.Member(GameBridge.Member(NetGroups.ByHandle(handle),
                    "OrdersHandlers"), "OrdersQueue") : null;
                object before = GameBridge.Member(queue, "LastOrder");
                string keep = NetCoop.CurrentOwner;
                NetMessage result;
                NetCoop.Enter(_mySeat);
                try { result = NetCmd.Execute(cmd, LocalEnv()); }
                finally { NetCoop.Enter(keep); }
                NetReader reader = new NetReader(result.Payload);
                ushort request = reader.U16();
                if (!reader.Bool()) return;      // the group is not on this machine (yet)
                LocalOrders++;
                if (moving)
                {
                    object order = GameBridge.Member(queue, "LastOrder");
                    if (order == null || ReferenceEquals(before, order)) return;
                    NetGroups.RememberTarget(handle, mx, mz);
                    PendingOrder pending;
                    if (_pendingOrders.TryGetValue(request, out pending))
                        pending.Move = NetGroups.BeginLocalMove(handle, order, false);
                }
            }
            catch (Exception e) { ModPackLog.Warn("local order: " + e.Message); }
        }

        /// <summary>Orders the guest carried out here instead of waiting for the host.</summary>
        public static int LocalOrders { get; private set; }

        /// <summary>
        /// The guest's own bridge: handles resolve against its own copies of the groups,
        /// so an order can run right here. Nothing the host owns has an entry - no purse,
        /// no tide, no pact, no combat.
        /// </summary>
        private static NetCmd.Env LocalEnv()
        {
            return new NetCmd.Env
            {
                ResolveGroup = delegate(int handle) { return NetGroups.ByHandle(handle); },
                ClearTarget = delegate(object group) { NetHost.ClearTarget(group); },
                GroundMove = NetWorld.MoveGround,
                OrderMoveGroup = delegate(object group, float mx, float mz)
                {
                    NetWorld.MoveGroup(group, mx, mz);
                }
            };
        }

        // ------------------------------------------------------- sessions

        // Room state the accept loop needs when a socket arrives.
        private static int _hostPort;
        private static int _hostFingerprint;
        private static int _hostCityTx, _hostCityTy, _hostCityZoom;
        private static float _hostBaseRetryAt;
        private static string _hostLanAddress = "";
        private static string _selectedInviteIp = "";
        // 中继座位：每台大厅各预留一组隧道，一条隧道只服务一个客人。
        private sealed class RelaySeat
        {
            public string Url = "";
            public NetLink Link;
            public bool Bound;
            public float RetryAt;
        }
        private static readonly List<RelaySeat> _relaySeats = new List<RelaySeat>();
        private static readonly Dictionary<string, int> _relayFailStreak = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        /// <summary>每台服务器预留几个客人座位，和服务端的 IFZ_RELAY_SEATS 对齐。</summary>
        private const int RelaySeatsPerServer = 7;
        /// <summary>
        /// 最多往几台大厅开隧道。座位是按台数线性堆的（每台 7 条），列表由服务端下发，
        /// 不设上限的话别人往 servers.json 里塞八台，房主一开房就是 56 条跨境 TCP。
        /// </summary>
        private const int RelayMaxLobbies = 3;
        private static string _relayCode = "";

        private static bool RelayReady()
        {
            if (string.IsNullOrEmpty(_relayCode)) return false;
            foreach (RelaySeat seat in _relaySeats)
                if (!seat.Bound && seat.Link != null && seat.Link.Connected && !seat.Link.HasPendingMessages) return true;
            return false;
        }

        private static void HostRoom()
        {
            string refusal = SessionRequestRefusal(NetMenuConfig.RoleHost);
            if (refusal != null) { PushNotice(refusal, 10f); return; }
            int fingerprint = MapFingerprint();
            if (fingerprint == 0) { ModPackLog.Warn("host: no world yet"); return; }
            // One listener for the whole room. The old single-session path could not do
            // this: NetLink.Listen accepts one socket and stops listening.
            if (!NetServer.Start(_s.Port))
            {
                // The player picked "host" and would otherwise sit in front of a room that
                // never existed: say it, and say what to do about it.
                ModPackLog.Warn("host: cannot listen on port " + _s.Port
                                + " (" + NetServer.LastError + ")");
                PushNotice("端口 " + _s.Port + " 没开成（可能被占用）。换一个端口，"
                           + "或关掉占用它的程序再试。", 20f);
                ModPackHud.SetNetLine("开房失败：端口 " + _s.Port + " 被占用");
                Telemetry.Event("net", "host.listen-failed", delegate(Newtonsoft.Json.Linq.JObject f)
                {
                    f["port"] = _s.Port;
                    f["why"] = Telemetry.Scrub(NetServer.LastError);
                });
                _pendingSession = null;
                return;
            }
            // Commit game state only after the fallible listener acquisition succeeds.
            ResetRoomTransient();
            GameBridge.ClearResolveCache();
            NetUnits.Unbind(); NetUnits.Bind();
            NetGroups.Reset(); NetGroups.Bind();
            NetCombat.Bind();
            NetMenuConfig.ClearLobbySelection();
            _joinWorldId = _joinRoomId = _joinRelayCode = "";
            SteamBridge.RetryUnavailable();
            string myName = string.IsNullOrEmpty(_s.PlayerName) ? "房主" : _s.PlayerName;
            NetPeer hostSeat = NetPeerRegistry.StartHost(myName, SteamBridge.Identity(AssetDir()));
            _mySeat = hostSeat == null ? "p0" : hostSeat.Owner;
            NetBases.MigrateLegacyHostSeat(_mySeat);
            NetAdmin.Load(AssetDir());
            NetPopulation.AttributeHostCitizens();
            if (!NetEnding.Running) NetEnding.Reset();
            NetCoop.EnsureWorldId();
            _roomId = Guid.NewGuid().ToString("N");
            _hostPort = NetServer.Port;
            _hostFingerprint = fingerprint;
            _hostCityZoom = 0;
            int tx, ty, zoom;
            if (ReadCityCoordinate(out tx, out ty, out zoom))
            {
                _hostCityTx = tx;
                _hostCityTy = ty;
                _hostCityZoom = zoom;
            }
            _hosting = true;
            _hostBaseRetryAt = Time.unscaledTime;
            RegisterHostBase();
            unchecked { _roomGeneration++; }
            _nativeSavesInProgress = 0;
            NetDiscovery.StartBeacon(PlayerLabelForRoom(), _hostPort,
                delegate { return CityName(); },
                delegate { return NetPeerRegistry.ActiveCount; }, NetCoop.WorldId, _roomId);
            ModPackLog.Info("hosting on port " + _hostPort
                            + " | seats=" + NetPeerRegistry.MaxPeers);
            Telemetry.Event("net", "host.listening", delegate(Newtonsoft.Json.Linq.JObject f)
            {
                f["port"] = _hostPort;
                f["seats"] = NetPeerRegistry.MaxPeers;
                f["steam"] = _s.LobbyEnabled && SteamP2P.Available;
                f["lobby_on"] = _s.LobbyEnabled;
            });
            NetLinkStat.Reset();

            if (!_s.LobbyEnabled)
            {
                PushNotice("局域网房间已开放，TCP 端口 " + _hostPort + "。可在房间内切换并复制组网地址。", 12f);
                return;
            }

            // 先生成中转码并按台预留座位隧道，再登记大厅：大厅要把它一起公布。
            OpenRelay();
            // 把房间登记到联机大厅：朋友不用问 IP，搜房间名或房间号就能找到。
            LobbyRegister();

            PushNotice("房间已开放，正在准备联机邀请。" + (SteamP2P.Available
                ? "也可用 Steam ID 加入：" + SteamP2P.MyId : "局域网端口：" + _hostPort), 12f);
        }

        /// <summary>
        /// 房主开房后把房间登记到联机大厅。失败只写日志：局域网发现与手动 IP 仍然可用，
        /// 大厅是增强不是前置条件。
        /// </summary>
        private static void LobbyRegister()
        {
            StopCloudflareHost();
            System.Threading.Thread previousHeartbeat = NetLobby.StopHeartbeat();
            var previousLeases = new List<NetLobby.Lease>(_lobbyLeases);
            CancelLobbyRegistration(previousLeases);
            _lobbyReg = null;
            _lobbyLeases.Clear();
            ForgetLobbyLeases(previousLeases, previousHeartbeat);
            if (_s == null || !_hosting || !_s.LobbyEnabled) return;
            string name = PlayerLabelForRoom();
            List<string> urls = MenuInject.LobbyUrls();
            NetLobby.PreferResponsive(urls);
            NetLobby.PreferLowestLatency(urls);
            int generation = _roomGeneration, port = _hostPort > 0 ? _hostPort : _s.Port, players = NetPeerRegistry.ActiveCount;
            string city = CityName(), steam = SteamP2P.MyId, relay = RelayReady() ? _relayCode : "";
            string worldId = NetCoop.WorldId, roomId = _roomId;
            var registrationBatch = new LobbyRegistrationBatch();
            System.Threading.CancellationToken registrationToken = registrationBatch.Cancellation.Token;
            lock (LobbyRegistrationGate) _lobbyRegisterBatch = registrationBatch;
            bool queued = QueueLobbyRegistrationWork(registrationBatch, delegate
            {
                if (registrationToken.IsCancellationRequested) return;
                var routes = NetDiscovery.HostRoutes ?? NetDiscovery.ReadRoutes();
                string ip = routes.Length > 0 ? routes[0].Ip : "";
                NetPatches.Post(delegate
                {
                    if (!registrationToken.IsCancellationRequested
                        && generation == _roomGeneration && _hosting) _hostLanAddress = ip;
                });
                int remaining = urls.Count;
                for (int i = 0; i < urls.Count; i++)
                {
                    if (registrationToken.IsCancellationRequested) break;
                    int idx = i;
                    QueueLobbyRegistrationWork(registrationBatch, delegate
                    {
                        if (registrationToken.IsCancellationRequested
                            || System.Threading.Volatile.Read(ref _roomGeneration) != generation) return;
                        var lease = new NetLobby.Lease
                        {
                            Url = urls[idx], Name = name, City = city, Ip = ip, Port = port, Players = players,
                            SteamId = steam, Relay = relay, WorldId = worldId, RoomId = roomId
                        };
                        NetLobby.Registration reg;
                        if (!NetLobby.HeartbeatOrRecoverCancelable(lease, players, out reg,
                                registrationToken))
                            ModPackLog.Warn("lobby register failed at " + lease.Url);
                        bool current;
                        lock (LobbyRegistrationGate)
                        {
                            current = !registrationToken.IsCancellationRequested
                                && System.Threading.Volatile.Read(ref _roomGeneration) == generation
                                && _hosting
                                && ReferenceEquals(_lobbyRegisterBatch, registrationBatch);
                            if (current) PendingLobbyLeases.Add(lease);
                        }
                        if (!current)
                        {
                            if (lease.Registered) UnregisterLateLobbyLease(lease);
                            return;
                        }
                        NetPatches.Post(delegate
                        {
                            bool accepted;
                            lock (LobbyRegistrationGate)
                            {
                                accepted = !registrationToken.IsCancellationRequested
                                    && generation == _roomGeneration && _hosting
                                    && PendingLobbyLeases.Remove(lease);
                            }
                            if (!accepted) return;
                            int position = _lobbyLeases.FindIndex(item => urls.IndexOf(item.Url) > idx);
                            if (position < 0) position = _lobbyLeases.Count;
                            _lobbyLeases.Insert(position, lease);
                            if (lease.IsCloudflare && lease.Registered)
                            {
                                StartCloudflareHost(lease, generation, reg);
                            }
                            // A slow directory must not delay publishing a newly ready relay on a live one.
                            if (_lobbyLeases.Count == 1)
                                NetLobby.StartHeartbeat(_lobbyLeases, delegate { return NetPeerRegistry.ActiveCount; },
                                    onRenewed: (renewedLease, registration) =>
                                    {
                                        if (!renewedLease.IsCloudflare || registration == null) return;
                                        NetPatches.Post(delegate
                                        {
                                            if (generation == _roomGeneration && _hosting)
                                            {
                                                CloudflareWebRtcHost active =
                                                    CloudflareHostFor(renewedLease.Url);
                                                if (active != null)
                                                {
                                                    RememberCloudflareRegistration(
                                                        renewedLease.Url, registration);
                                                    active.Reconfigure(renewedLease.SignalUrl,
                                                        renewedLease.HostToken);
                                                    if (active.SignallingReady)
                                                        SetLobbyInvite(registration);
                                                }
                                                else StartCloudflareHost(
                                                    renewedLease, generation, registration);
                                            }
                                        });
                                    },
                                    onAvailable: (live, checkedCount) => NetPatches.Post(delegate
                                    {
                                        if (generation != _roomGeneration || !_hosting || !_lobbyLeases.Contains(lease)) return;
                                        if (checkedCount != _lobbyLeases.Count) return;
                                        if (lease.IsCloudflare) return;
                                        if (_lobbyReg != null && live.Exists(r => r.Code == _lobbyReg.Code)) return;
                                        SetLobbyInvite(live.Count == 0 ? null : live[0]);
                                    }));
                            else NetLobby.AddHeartbeatLease(lease, position);
                            NetLobby.UpdatePlayers(NetPeerRegistry.ActiveCount);
                            NetLobby.UpdateRelay(RelayReady() ? _relayCode : "");
                            if (_lobbyReg == null && reg != null && !lease.IsCloudflare)
                                SetLobbyInvite(reg);
                            if (--remaining != 0) return;
                            if (_lobbyReg == null)
                                PushNotice("房间已开，大厅暂时连不上。将自动重试登记。", 12f);
                            else Telemetry.Event("lobby", "register.ok", delegate(Newtonsoft.Json.Linq.JObject f)
                            {
                                f["lobbies"] = _lobbyLeases.FindAll(l => l.Registered).Count;
                                f["code_len"] = _lobbyReg.Code.Length;
                            });
                        });
                    });
                }
            });
            if (!queued)
            {
                CancelLobbyRegistration();
            }
        }

        private static bool QueueLobbyWork(System.Threading.WaitCallback work)
        {
            return QueueLobbyWorkCore(work, false);
        }

        private static bool QueueLobbyRelease(System.Threading.WaitCallback work)
        {
            return QueueLobbyWorkCore(work, true);
        }

        private static bool QueueLobbyWorkCore(System.Threading.WaitCallback work, bool allowClosed)
        {
            if (work == null) return false;
            TaskCompletionSource<bool> finished =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (LobbyReleaseGate)
            {
                if (!allowClosed && !_lobbyWorkOpen) return false;
                LobbyReleases.Add(finished.Task);
            }
            System.Threading.WaitCallback run = delegate
            {
                try { work(null); }
                catch (Exception e)
                {
                    ModPackLog.Warn("lobby background work failed: " + e.GetType().Name
                                    + ": " + e.Message);
                }
                finally
                {
                    lock (LobbyReleaseGate) LobbyReleases.Remove(finished.Task);
                    finished.TrySetResult(true);
                }
            };
            bool queued = false;
            try { queued = System.Threading.ThreadPool.QueueUserWorkItem(run); }
            catch (Exception e)
            {
                ModPackLog.Warn("lobby background work could not start: " + e.Message);
            }
            if (queued) return true;
            try
            {
                var fallback = new System.Threading.Thread(delegate() { run(null); });
                fallback.IsBackground = true;
                fallback.Name = "ifz-lobby-cleanup";
                fallback.Start();
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("lobby cleanup fallback could not start: " + e.Message);
            }
            lock (LobbyReleaseGate) LobbyReleases.Remove(finished.Task);
            finished.TrySetResult(true);
            return false;
        }

        private static void CloseLobbyWorkGate()
        {
            lock (LobbyReleaseGate) _lobbyWorkOpen = false;
        }

        private static void OpenLobbyWorkGate()
        {
            lock (LobbyReleaseGate) _lobbyWorkOpen = true;
        }

        private static System.Threading.CancellationTokenSource ReleaseLobbyRegistrationWorkerLocked(
            LobbyRegistrationBatch batch)
        {
            if (batch == null) return null;
            if (batch.Workers > 0) batch.Workers--;
            if (!batch.Retired || batch.Workers != 0 || batch.Disposed) return null;
            batch.Disposed = true;
            return batch.Cancellation;
        }

        private static void CompleteLobbyRegistrationWorker(LobbyRegistrationBatch batch)
        {
            System.Threading.CancellationTokenSource dispose;
            lock (LobbyRegistrationGate)
                dispose = ReleaseLobbyRegistrationWorkerLocked(batch);
            if (dispose != null) dispose.Dispose();
        }

        private static bool QueueLobbyRegistrationWork(
            LobbyRegistrationBatch batch, System.Threading.WaitCallback work)
        {
            if (batch == null || work == null) return false;
            System.Threading.CancellationToken token;
            lock (LobbyRegistrationGate)
            {
                if (batch.Retired || batch.Disposed) return false;
                batch.Workers++;
                token = batch.Cancellation.Token;
            }
            bool queued = QueueLobbyWork(delegate
            {
                try { work(token); }
                finally { CompleteLobbyRegistrationWorker(batch); }
            });
            if (!queued) CompleteLobbyRegistrationWorker(batch);
            return queued;
        }

        private static void CancelLobbyRegistration(List<NetLobby.Lease> pending = null)
        {
            LobbyRegistrationBatch batch;
            lock (LobbyRegistrationGate)
            {
                batch = _lobbyRegisterBatch;
                _lobbyRegisterBatch = null;
                if (batch != null)
                {
                    // Hold one lease until Cancel has finished invoking callbacks.
                    batch.Retired = true;
                    batch.Workers++;
                }
                if (pending != null)
                {
                    pending.AddRange(PendingLobbyLeases);
                    PendingLobbyLeases.Clear();
                }
            }
            if (batch == null) return;
            try { batch.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
            finally { CompleteLobbyRegistrationWorker(batch); }
        }

        private static void UnregisterLateLobbyLease(NetLobby.Lease lease)
        {
            if (lease == null || !lease.Registered || !TryClaimLobbyLeaseRelease(lease)) return;
            try
            {
                bool removed = NetLobby.Unregister(lease.Url, lease.Code,
                    string.IsNullOrEmpty(lease.Token) ? lease.HostToken : lease.Token);
                ModPackLog.Info("late lobby unregister " + (removed ? "ok" : "failed")
                                + " | " + lease.Url);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("late lobby unregister failed: " + e.Message);
            }
        }

        private static bool TryClaimLobbyLeaseRelease(NetLobby.Lease lease)
        {
            return lease != null
                && System.Threading.Interlocked.CompareExchange(ref lease.ReleaseClaimed, 1, 0) == 0;
        }

        private static void StartCloudflareHost(NetLobby.Lease lease, int generation,
                                                NetLobby.Registration registration)
        {
            if (lease == null || !lease.IsCloudflare || string.IsNullOrEmpty(lease.SignalUrl)
                || string.IsNullOrEmpty(lease.HostToken))
                return;
            StopCloudflareHost(lease.Url);
            RememberCloudflareRegistration(lease.Url, registration);
            var host = new CloudflareWebRtcHost(lease.SignalUrl, lease.HostToken);
            host.PeerReady += delegate(string peerId, WebRtcDataChannelLink link)
            {
                NetPatches.Post(delegate
                {
                    if (generation != _roomGeneration || !_hosting
                        || !ReferenceEquals(CloudflareHostFor(lease.Url), host))
                    { link.Dispose(); return; }
                    if (!CanAcceptHostSession())
                    {
                        link.Dispose();
                        PushNotice("房间已满或正在关闭，新的 WebRTC 客人未能加入。", 10f);
                        return;
                    }
                    NetSession session = new NetSession(NetRole.Host, ModVersion());
                    Wire(session);
                    SetSessionCity(session);
                    session.HostOn(link, _hostFingerprint);
                    TrackHostSession(session);
                    string route = link.CandidateType == "relay"
                        ? "Cloudflare 中转" : "WebRTC P2P";
                    ModPackLog.Info("accepted Cloudflare WebRTC peer " + peerId + " via " + route);
                    Telemetry.Event("net", "join.webrtc", delegate(Newtonsoft.Json.Linq.JObject f)
                    {
                        f["candidate"] = link.CandidateType;
                    });
                });
            };
            host.PeerDropped += delegate(string peerId, string reason)
            {
                NetPatches.Post(delegate
                {
                    if (generation != _roomGeneration || !_hosting
                        || !ReferenceEquals(CloudflareHostFor(lease.Url), host)) return;
                    ModPackLog.Warn("Cloudflare WebRTC peer " + peerId + " failed: " + reason);
                    PushNotice("一名 WebRTC 客人未能建立连接：" + PlainReason(reason), 12f);
                });
            };
            host.SignallingFailed += delegate(string reason)
            {
                NetPatches.Post(delegate
                {
                    if (generation != _roomGeneration || !_hosting
                        || !ReferenceEquals(CloudflareHostFor(lease.Url), host)) return;
                    ModPackLog.Warn("Cloudflare signalling unavailable: " + reason);
                    PushNotice("Cloudflare 大厅信令暂时不可用；已建立的连接、局域网和手工连接不受影响。", 15f);
                });
            };
            host.SignallingOpened += delegate
            {
                NetPatches.Post(delegate
                {
                    if (generation != _roomGeneration || !_hosting
                        || !ReferenceEquals(CloudflareHostFor(lease.Url), host)) return;
                    NetLobby.Registration current = CurrentCloudflareRegistration(lease.Url);
                    if (current != null) SetLobbyInvite(current);
                });
            };
            host.SignallingClosed += delegate
            {
                NetPatches.Post(delegate
                {
                    if (generation != _roomGeneration || !_hosting
                        || !ReferenceEquals(CloudflareHostFor(lease.Url), host)) return;
                    NetLobby.Registration current =
                        CurrentCloudflareRegistration(lease.Url);
                    if (current != null && _lobbyReg != null
                        && _lobbyReg.Code == current.Code)
                        SetLobbyInvite(null);
                });
            };
            _cloudflareHosts[lease.Url] = host;
            if (!host.Start())
            {
                if (ReferenceEquals(CloudflareHostFor(lease.Url), host))
                    _cloudflareHosts.Remove(lease.Url);
                RememberCloudflareRegistration(lease.Url, null);
                host.Dispose();
                PushNotice("Cloudflare WebRTC 未能启动；仍可使用局域网、TCP 和 Steam。", 15f);
            }
        }

        private static CloudflareWebRtcHost CloudflareHostFor(string url)
        {
            CloudflareWebRtcHost host;
            return !string.IsNullOrEmpty(url) && _cloudflareHosts.TryGetValue(url, out host)
                ? host : null;
        }

        private static void RememberCloudflareRegistration(string url,
                                                            NetLobby.Registration registration)
        {
            if (string.IsNullOrEmpty(url)) return;
            lock (LobbyRegistrationGate)
            {
                if (registration == null) _cloudflareRegistrations.Remove(url);
                else _cloudflareRegistrations[url] = registration;
            }
        }

        private static NetLobby.Registration CurrentCloudflareRegistration(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            lock (LobbyRegistrationGate)
            {
                NetLobby.Registration registration;
                return _cloudflareRegistrations.TryGetValue(url, out registration)
                    ? registration : null;
            }
        }

        private static void StopCloudflareHost(string url = null, bool deferDisposal = false)
        {
            if (!string.IsNullOrEmpty(url))
            {
                RememberCloudflareRegistration(url, null);
                CloudflareWebRtcHost one;
                if (_cloudflareHosts.TryGetValue(url, out one))
                {
                    _cloudflareHosts.Remove(url);
                    DisposeCloudflareHosts(new List<CloudflareWebRtcHost> { one }, deferDisposal);
                }
                return;
            }
            var hosts = new List<CloudflareWebRtcHost>(_cloudflareHosts.Values);
            _cloudflareHosts.Clear();
            lock (LobbyRegistrationGate) _cloudflareRegistrations.Clear();
            DisposeCloudflareHosts(hosts, deferDisposal);
        }

        private static void DisposeCloudflareHosts(List<CloudflareWebRtcHost> hosts, bool defer)
        {
            if (!defer)
            {
                for (int i = 0; i < hosts.Count; i++)
                    if (hosts[i] != null) hosts[i].Dispose();
                return;
            }
            bool queued = QueueLobbyWork(delegate
            {
                System.Threading.Thread.Sleep(350);
                for (int i = 0; i < hosts.Count; i++)
                    try { if (hosts[i] != null) hosts[i].Dispose(); }
                    catch (Exception) { }
            });
            if (queued) return;
            for (int i = 0; i < hosts.Count; i++)
                try { if (hosts[i] != null) hosts[i].Dispose(); }
                catch (Exception) { }
        }

        private static void SetLobbyInvite(NetLobby.Registration reg)
        {
            _lobbyReg = reg;
            SetMenuRoomCode(reg == null ? "" : reg.Code);
            if (reg != null) PushNotice("房间已登记，朋友搜索房间号 " + reg.Code + " 或房间名即可加入。", 12f);
        }

        /// <summary>
        /// 开房时按配置里的每一台大厅各预留一组座位隧道。
        /// 没有 Steam、房主也不能开端口时，这是唯一的联机路径。失败只写日志。
        /// </summary>
        private static void OpenRelay()
        {
            if (string.IsNullOrEmpty(_relayCode)) _relayCode = NewRelayCode();
            List<string> urls = MenuInject.LobbyUrls();
            urls.RemoveAll(NetLobby.IsCloudflareUrl);
            NetLobby.PreferResponsive(urls);
            NetLobby.PreferLowestLatency(urls);
            int opened = 0, relayHosts = 0;
            for (int u = 0; u < urls.Count && relayHosts < RelayMaxLobbies; u++)
            {
                string host;
                int port;
                string scheme;
                if (!ParseLobbyEndpoint(urls[u], out host, out port, out scheme))
                {
                    ModPackLog.Warn("relay: cannot parse lobby url " + urls[u]);
                    continue;
                }
                relayHosts++;
                _relaySeats.Add(new RelaySeat { Url = urls[u] });
                opened++;
                ModPackLog.Info("relay: probing " + host + ":" + port + " room=" + _relayCode);
            }
            ModPackLog.Info("relay: " + opened + " lobby probe(s)");
        }

        private static string NewRelayCode()
        {
            System.Random rng = new System.Random();
            char[] chars = new char[NetLobby.CodeLength];
            for (int i = 0; i < chars.Length; i++)
                chars[i] = NetLobby.CodeChars[rng.Next(NetLobby.CodeChars.Length)];
            return new string(chars);
        }

        /// <summary>把大厅 URL 拆成隧道需要的 host:port；路径固定 /relay。</summary>
        private static bool ParseLobbyEndpoint(string url,
                                               out string host, out int port, out string scheme)
        {
            host = "";
            port = 0;
            scheme = "";
            if (string.IsNullOrEmpty(url)) return false;
            int sep = url.IndexOf("://", StringComparison.Ordinal);
            if (sep >= 0)
            {
                scheme = url.Substring(0, sep);
                url = url.Substring(sep + 3);
            }
            int slash = url.IndexOf('/');
            if (slash >= 0) url = url.Substring(0, slash);
            int colon = url.LastIndexOf(':');
            if (colon <= 0) return false;
            host = url.Substring(0, colon);
            if (!int.TryParse(url.Substring(colon + 1), out port)) return false;
            return !string.IsNullOrEmpty(host) && port > 0 && port <= 65535;
        }

        private sealed class RelayCandidate
        {
            internal string Url;
            internal int Index, Free = -1, Ping = int.MaxValue;
            internal bool Cooling, CompareGameRtt, SeatRequested;
            internal Task<NetLobby.RelayHint> Probe;
            internal int Tier { get { return Free > 0 ? 0 : Cooling ? 3 : Free < 0 ? 1 : 2; } }

            internal static int Compare(RelayCandidate a, RelayCandidate b)
            {
                int order = a.Tier.CompareTo(b.Tier);
                if (order == 0) order = a.Ping.CompareTo(b.Ping);
                if (order == 0) order = b.Free.CompareTo(a.Free);
                return order != 0 ? order : a.Index.CompareTo(b.Index);
            }
        }

        private static IEnumerable<RelayCandidate> RankRelayHosts(string code, List<string> urls, NetLobby.Room selected,
                                                                  Func<bool> cancelled, Func<bool> hasTunnel)
        {
            var candidates = new List<RelayCandidate>(urls.Count);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (string url in urls)
            {
                var node = new RelayCandidate { Url = url, Index = candidates.Count, Cooling = NetLobby.Deprioritized(url) };
                NetLobby.RelayHint hint;
                if (!node.Cooling && selected != null && selected.Relay == code && selected.RelayHints != null
                    && selected.RelayHints.TryGetValue(url, out hint)
                    && now - hint.At < 10L * System.Diagnostics.Stopwatch.Frequency)
                {
                    node.Ping = hint.Ping;
                    node.Free = hint.Free;
                }
                candidates.Add(node);
            }

            // Only the join worker ranks nodes. Keep outstanding lookups alive across a
            // failed CONNECT, and cancel them when the caller accepts a tunnel or leaves.
            System.Diagnostics.Stopwatch elapsed = null;
            using (var stop = new System.Threading.CancellationTokenSource())
            {
                try
                {
                    while (candidates.Count > 0 && !cancelled())
                    {
                        bool needsRanking = candidates.Count > 1;
                        if (needsRanking && !hasTunnel())
                        {
                            // A row may be selected while other directories are still loading.
                            // Probe missing seats immediately. Refresh full hints only after
                            // exhausting advertised seats, sharing the same lookup deadline.
                            bool advertised = candidates.Exists(n => n.Free > 0);
                            foreach (RelayCandidate node in candidates)
                            {
                                if (node.SeatRequested || advertised && node.Free >= 0) continue;
                                if (elapsed == null) elapsed = System.Diagnostics.Stopwatch.StartNew();
                                if (elapsed.ElapsedMilliseconds >= 2300) break;
                                node.SeatRequested = true;
                                node.Probe = NetLobby.RelaySeatsAsync(node.Url, code, stop.Token);
                            }
                        }
                        var pending = new List<Task>();
                        foreach (RelayCandidate node in candidates)
                        {
                            if (node.Probe == null) continue;
                            if (!node.Probe.IsCompleted) { pending.Add(node.Probe); continue; }
                            NetLobby.RelayHint result = node.Probe.GetAwaiter().GetResult();
                            node.Probe = null;
                            node.Free = result.Free;
                            node.Ping = result.Ping;
                            node.Cooling = NetLobby.Deprioritized(node.Url);
                        }
                        candidates.Sort(RelayCandidate.Compare);
                        // Seat replies arriving while we measured the first tunnel count,
                        // but never wait for a stalled directory once a tunnel is usable.
                        if (hasTunnel() && candidates[0].Free <= 0) yield break;
                        if (needsRanking && candidates[0].Free <= 0 && pending.Count > 0 && elapsed.ElapsedMilliseconds < 2300)
                        {
                            Task[] replies = pending.ToArray();
                            while (!cancelled() && elapsed.ElapsedMilliseconds < 2300 && Task.WaitAny(replies, 50) < 0) { }
                            continue;
                        }
                        RelayCandidate next = candidates[0];
                        candidates.RemoveAt(0);
                        next.CompareGameRtt = hasTunnel() || pending.Count > 0 || candidates.Exists(n => n.Free > 0);
                        yield return next;
                    }
                }
                finally { stop.Cancel(); }
            }
        }

        /// <summary>
        /// 每条中转隧道就位后包成一个 session，和 TCP accept / Steam pending 同级。
        /// 一条隧道只服务一个客人，所以座位分配和广播都不用改。
        /// </summary>
        private static void ServiceRelayHosts()
        {
            if (!_hosting) return;
            for (int i = 0; i < _relaySeats.Count; i++)
            {
                RelaySeat seat = _relaySeats[i];
                if (seat == null) continue;
                if (seat.Link == null)
                {
                    if (Time.unscaledTime < seat.RetryAt) continue;
                    string host, scheme;
                    int port;
                    if (!ParseLobbyEndpoint(seat.Url, out host, out port, out scheme)) continue;
                    seat.Link = NetLink.Tunnel(host, port,
                        "CONNECT /relay?room=" + _relayCode + "&role=host HTTP/1.1");
                    seat.Bound = false;
                }
                NetLink link = seat.Link;
                if (seat.Bound && link.Connected) continue;
                if (!link.Connected)
                {
                    if (seat.Bound || !string.IsNullOrEmpty(link.LastError))
                    {
                        int streak = 0;
                        if (!seat.Bound && !string.IsNullOrEmpty(seat.Url))
                        {
                            _relayFailStreak.TryGetValue(seat.Url, out streak);
                            streak++;
                            _relayFailStreak[seat.Url] = streak;
                        }
                        if (streak <= 1 || streak % 7 == 0)
                            ModPackLog.Warn("relay seat " + i + " (" + seat.Url + "): "
                                            + link.LastError);
                        if (seat.Bound) link.CloseAfterFlush();
                        else link.Dispose();
                        seat.Link = null;
                        seat.Bound = false;
                        int step = Math.Min(4, Math.Max(0, streak / RelaySeatsPerServer));
                        float delay = 3f * (1 << step);
                        seat.RetryAt = Time.unscaledTime + Math.Min(45f, delay);
                    }
                    continue;
                }
                if (!string.IsNullOrEmpty(seat.Url)) _relayFailStreak.Remove(seat.Url);
                EnsureRelaySeats(seat.Url);
                if (!link.HasPendingMessages) continue;
                if (!CanAcceptHostSession()) continue;
                NetSession s = new NetSession(NetRole.Host, ModVersion());
                Wire(s);
                SetSessionCity(s);
                s.HostOn(link, _hostFingerprint);
                TrackHostSession(s);
                seat.Bound = true;
                ModPackLog.Info("relay: seat " + i + " bound to a session via " + seat.Url);
            }
            if (_lobbyLeases.Count > 0) NetLobby.UpdateRelay(RelayReady() ? _relayCode : "");
        }

        private static void EnsureRelaySeats(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            int count = 0;
            for (int i = 0; i < _relaySeats.Count; i++)
                if (_relaySeats[i] != null
                    && string.Equals(_relaySeats[i].Url, url, StringComparison.OrdinalIgnoreCase)) count++;
            while (count++ < RelaySeatsPerServer)
                _relaySeats.Add(new RelaySeat { Url = url });
        }

        /// <summary>关掉房主预留的座位隧道，中转码作废。</summary>
        private static void CloseRelay(bool immediate = false)
        {
            for (int i = 0; i < _relaySeats.Count; i++)
            {
                RelaySeat seat = _relaySeats[i];
                if (seat != null && seat.Link != null)
                {
                    try
                    {
                        NetLink tcp = seat.Link as NetLink;
                        if (immediate && tcp != null) tcp.DisposeImmediate();
                        else if (seat.Bound && !immediate) seat.Link.CloseAfterFlush();
                        else seat.Link.Dispose();
                    }
                    catch (Exception) { }
                }
            }
            _relaySeats.Clear();
            _relayFailStreak.Clear();
            _relayCode = "";
        }

        /// <summary>关房时逐台注销，不留幽灵条目；心跳一起停。</summary>
        private static void LobbyUnregister(bool waitForRelease = false, bool shutdown = false)
        {
            StopCloudflareHost(null, !shutdown);
            System.Threading.Thread heartbeat = NetLobby.StopHeartbeat();
            List<NetLobby.Lease> leases = new List<NetLobby.Lease>(_lobbyLeases);
            _lobbyLeases.Clear();
            CancelLobbyRegistration(leases);
            // 兼容只有一台、且是旧路径登记的场合。
            if (leases.Count == 0 && _lobbyReg != null)
                leases.Add(new NetLobby.Lease(MenuInject.LobbyUrl(),
                                               _lobbyReg.Code, _lobbyReg.Token));
            _lobbyReg = null;
            SetMenuRoomCode("");
            ForgetLobbyLeases(leases, heartbeat, waitForRelease);
        }

        private static void ForgetLobbyLeases(List<NetLobby.Lease> leases,
                                              System.Threading.Thread heartbeat = null,
                                              bool waitForRelease = false)
        {
            if (leases == null || leases.Count == 0) return;
            bool queued = QueueLobbyRelease(delegate
            {
                if (heartbeat != null)
                    heartbeat.Join(waitForRelease ? 1200 : 1500);
                System.Threading.Tasks.Parallel.ForEach(leases, delegate(NetLobby.Lease lease)
                {
                    if (lease == null || !lease.Registered
                        || !TryClaimLobbyLeaseRelease(lease)) return;
                    try
                    {
                        bool removed = NetLobby.Unregister(lease.Url, lease.Code, lease.Token);
                        ModPackLog.Info("lobby unregister " + (removed ? "ok" : "failed")
                                        + " | " + lease.Url);
                    }
                    catch (Exception e)
                    {
                        ModPackLog.Warn("lobby unregister failed: " + e.Message);
                    }
                });
            });
            if (queued) return;
            // Thread creation failed: do the smallest possible final attempt rather than
            // leaving a discoverable room behind indefinitely.
            if (heartbeat != null && waitForRelease)
                try { heartbeat.Join(1200); } catch (Exception) { }
            foreach (NetLobby.Lease lease in leases)
            {
                if (lease == null || !lease.Registered
                    || !TryClaimLobbyLeaseRelease(lease)) continue;
                try { NetLobby.Unregister(lease.Url, lease.Code, lease.Token); }
                catch (Exception) { }
            }
        }

        private static int RemainingShutdownWait(System.Diagnostics.Stopwatch elapsed)
        {
            int remaining = ShutdownCleanupWaitMs - (int)elapsed.ElapsedMilliseconds;
            return remaining > 0 ? remaining : 0;
        }

        private static void WaitForLobbyRelease(int timeoutMs)
        {
            if (timeoutMs <= 0) return;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < timeoutMs)
            {
                Task[] pending;
                lock (LobbyReleaseGate)
                {
                    if (LobbyReleases.Count == 0) return;
                    pending = new Task[LobbyReleases.Count];
                    LobbyReleases.CopyTo(pending);
                }
                int remaining = timeoutMs - (int)elapsed.ElapsedMilliseconds;
                if (remaining <= 0) return;
                try { Task.WaitAll(pending, remaining); }
                catch (Exception) { }
            }
        }

        private static bool TrackPendingRelayLink(NetLink link, int generation,
                                                  NetSession session)
        {
            if (link == null) return false;
            lock (PendingJoinGate)
            {
                if (System.Threading.Volatile.Read(ref _roomGeneration) != generation
                    || !ReferenceEquals(_session, session))
                    return false;
                PendingJoinLinks.Add(link);
                return true;
            }
        }

        private static bool TakePendingRelayLink(NetLink link)
        {
            lock (PendingJoinGate) return PendingJoinLinks.Remove(link);
        }

        private static bool TrackPendingCloudflareTicket(
            NetLobby.JoinTicket ticket, int generation, NetSession session,
            System.Threading.CancellationTokenSource cancel)
        {
            if (ticket == null || cancel == null) return false;
            lock (PendingJoinGate)
            {
                if (cancel.IsCancellationRequested
                    || System.Threading.Volatile.Read(ref _roomGeneration) != generation
                    || !ReferenceEquals(_session, session)
                    || !ReferenceEquals(_cloudflareJoinCancel, cancel))
                    return false;
                PendingCloudflareTickets.Add(ticket);
                return true;
            }
        }

        private static bool TakePendingCloudflareTicket(NetLobby.JoinTicket ticket)
        {
            lock (PendingJoinGate) return PendingCloudflareTickets.Remove(ticket);
        }

        private static bool CloudflareJoinCurrent(
            int generation, NetSession session,
            System.Threading.CancellationTokenSource cancel)
        {
            lock (PendingJoinGate)
                return !cancel.IsCancellationRequested
                    && System.Threading.Volatile.Read(ref _roomGeneration) == generation
                    && ReferenceEquals(_session, session)
                    && ReferenceEquals(_cloudflareJoinCancel, cancel);
        }

        /// <summary>主菜单面板可能已关闭；反射调用，找不到就默默跳过。</summary>
        private static void SetMenuRoomCode(string code)
        {
            try
            {
                Type mi = ReflectionUtil.FindType("IFZ.ModPack.MenuInject");
                MethodInfo set = mi == null ? null
                    : mi.GetMethod("SetRoomCode", BindingFlags.Public | BindingFlags.Static);
                if (set != null) set.Invoke(null, new object[] { code });
            }
            catch (Exception) { }
        }

        /// <summary>
        /// Main thread: turn accepted sockets into sessions. Capped per frame so a burst of
        /// joins cannot stall the simulation.
        /// </summary>
        private static void ServiceAccepts()
        {
            if (!_hosting || !NetServer.Running) return;
            for (int guard = 0; guard < 4; guard++)
            {
                if (!CanAcceptHostSession()) return;
                System.Net.Sockets.TcpClient client = NetServer.Take();
                if (client == null) return;
                NetLink link = NetLink.Accepted(client);
                NetSession s = new NetSession(NetRole.Host, ModVersion());
                Wire(s);
                // Seat the peer while it says Hello: Welcome has to carry its owner id, and
                // a full room must be refused before any world state is shipped.
                SetSessionCity(s);
                s.HostOn(link, _hostFingerprint);
                // 握手之前还没有 owner，也必须保留连接供下一帧继续泵送。
                TrackHostSession(s);
                ModPackLog.Info("accepted a guest connection (pending handshake)");
            }
        }

        private static string RestoreLegacyColony(string owner, string recipient)
        {
            if (!_hosting) return "只有房主能交还旧基地。";
            NetSession session = NetRoom.SessionOf(recipient);
            if (session == null || !session.Active) return "接收玩家已离房，请重新选择。";
            if (NetBases.Of(recipient) != null) return "该玩家已有总部，请先让尚未选择总部的本人加入。";
            string error = NetPeerRegistry.RestoreLegacyIdentity(owner, recipient);
            if (error != null) return error;
            NetRoom.Remove(recipient);
            session.Disconnect("colony restored; please rejoin");
            BroadcastRoster();
            PushNotice("已交还旧基地。请让该玩家重新加入房间，即可恢复原总部和物资。", 15f);
            return null;
        }

        private static void ShowLegacyRecovery(string colony, int page, int generation)
        {
            if (!_hosting || generation != _roomGeneration) { Refuse("房间已变化，请重新打开管理页。"); return; }
            var choices = new List<KeyValuePair<string, Action>>();
            string title, description;
            if (colony == null)
            {
                title = "选择旧基地";
                description = "玩家换电脑或无法恢复原身份时，房主可将旧基地交还本人。先选离线玩家的基地，再核对接收人。";
                foreach (string owner in NetPeerRegistry.UnlinkedColonies())
                {
                    string savedOwner = owner;
                    NetBases.Base home = NetBases.Of(owner);
                    string label = NetPeerRegistry.NameOf(owner) + (home == null ? "（暂无总部）"
                        : " 总部（" + home.X.ToString("0") + ", " + home.Z.ToString("0") + "）");
                    choices.Add(new KeyValuePair<string, Action>(label,
                        delegate { ShowLegacyRecovery(savedOwner, 0, generation); }));
                }
            }
            else
            {
                title = "选择接收玩家";
                description = "请原玩家先加入房间，暂不选择总部。核对对方画面上的身份核对码，再选择接收人。交还后，重新入房即可恢复旧基地。";
                foreach (NetPeer peer in NetPeerRegistry.Peers)
                {
                    if (!peer.Active || peer.Owner == "p0" || peer.AuthVersion != 1 || string.IsNullOrEmpty(peer.PublicKey) || NetBases.Of(peer.Owner) != null) continue;
                    string recipient = peer.Owner, name = UiText.Clip(UiText.StripTags(peer.Name), 18f);
                    NetSession recipientSession = NetRoom.SessionOf(recipient);
                    if (recipientSession == null || !recipientSession.Active) continue;
                    string identityCode = recipientSession.IdentityCode;
                    choices.Add(new KeyValuePair<string, Action>(name + " · " + identityCode, delegate
                    {
                        if (!_hosting || generation != _roomGeneration) { Refuse("房间已变化，请重新选择。"); return; }
                        NetBases.Base home = NetBases.Of(colony);
                        string where = home == null ? "暂无总部" : "总部坐标 " + home.X.ToString("0") + ", " + home.Z.ToString("0");
                        var confirm = new List<KeyValuePair<string, Action>> {
                            new KeyValuePair<string, Action>("确认交还", delegate
                            {
                                if (!_hosting || generation != _roomGeneration) { Refuse("房间已变化，请重新选择。"); return; }
                                if (!ReferenceEquals(NetRoom.SessionOf(recipient), recipientSession) || !recipientSession.Active)
                                { Refuse("接收玩家的连接已变化，请重新核对身份核对码。"); return; }
                                string error = RestoreLegacyColony(colony, recipient);
                                if (error != null) Refuse(error);
                            }) };
                        if (!DecisionPanel.ShowActions("将旧基地（" + where + "）交还给「" + name
                            + "」？\n请核对本人画面上的身份核对码：" + identityCode
                            + "。\n对方会离开当前房间，重新加入后恢复原总部、居民和资源。", "确认交还旧基地", confirm, null))
                            Refuse("原生确认窗口暂不可用，请稍后重试。");
                    }));
                }
            }
            if (choices.Count == 0) { Refuse(colony == null ? "没有需要交还的旧基地。" : "请先让原玩家加入房间，暂不选择总部。"); return; }
            if (!DecisionPanel.ShowActions(description, title, choices, null)) Refuse("原生选择窗口暂不可用，请稍后重试。");
        }

        /// <summary>
        /// Host side: wrap every freshly seen Steam peer in a session, exactly like the TCP
        /// accept queue. Steam has already punched the hole (or fallen back to its relay),
        /// so a room opened this way is joinable without any router configuration.
        /// </summary>
        private static void ServiceSteamAccepts()
        {
            if (!_hosting || !_s.LobbyEnabled || !SteamP2P.Available) return;
            int guard = 0;
            SteamLink link;
            while (guard++ < 4 && CanAcceptHostSession() && (link = SteamP2P.TakePending()) != null)
            {
                NetSession s = new NetSession(NetRole.Host, ModVersion());
                Wire(s);
                SetSessionCity(s);
                s.HostOn(link, _hostFingerprint);
                TrackHostSession(s);
                ModPackLog.Info("accepted a Steam peer (pending handshake)");
            }
        }

        private static void JoinRoom()
        {
            if (_session != null || _hosting || NetServer.Running)
            { PushNotice("你已经在房间或连接中，请先离开联机。", 10f); return; }
            NetLobby.Room selected = NetMenuConfig.SelectedRoomFor(_s.HostIp, _s.Port);
            if (!_reconnectAllowed)
            {
                _retryRelayNext = false;
                ResetRoomTransient();
                _joinWorldId = selected == null ? "" : selected.WorldId;
                _joinRoomId = selected == null ? "" : selected.RoomId;
                _joinRelayCode = selected != null ? selected.Relay
                    : NetMenuConfig.IsRelayCode(_s.HostIp) ? _s.HostIp.Trim().ToUpperInvariant()
                    : NetMenuConfig.RelayFallbackFor(_s.HostIp);
            }
            int fingerprint = GameStarted() ? MapFingerprint() : 0;
            NetSession s = new NetSession(NetRole.Client, ModVersion());
            s.ExpectedWorldId = _joinWorldId;
            s.ExpectedRoomId = _joinRoomId;
            s.ExpectedRelayCode = _joinRelayCode;
            if (string.IsNullOrEmpty(_joinWorldId) && string.IsNullOrEmpty(_joinRoomId)
                && string.IsNullOrEmpty(_joinRelayCode))
                s.OnRoomInfo = delegate { ConfirmManualRoom(s); };
            Wire(s);
            // What this machine presents as its seat identity: the Steam id, or a
            // generated per-install id on a build without Steam. Without it the host
            // would have only a display name - and every guest defaults to "survivor".
            if (NetMenuConfig.IsSteamId(_s.HostIp)) SteamBridge.RetryUnavailable();
            s.ClientKey = SteamBridge.Identity(AssetDir());
            s.LegacyIdentityDirectory = AssetDir();
            s.OnCityInfo += delegate { OnHostCityOffered(s); };
            if (ShouldUseCloudflare(selected, _s.HostIp))
            {
                JoinCloudflare(s, selected, fingerprint);
                return;
            }
            // Switching transports is scoped to this retry. A failed relay can return to Steam.
            if (_reconnectAllowed && _retryRelayNext && NetMenuConfig.IsRelayCode(_joinRelayCode))
            {
                _retryRelayNext = false;
                JoinRelay(s, fingerprint, _joinRelayCode);
                return;
            }
            if (NetMenuConfig.IsRelayCode(_s.HostIp))
            {
                string code = _s.HostIp.Trim().ToUpperInvariant();
                JoinRelay(s, fingerprint, code);
                return;
            }
            // A Steam id in the address box means "use Steam P2P": Steam punches the hole
            // and relays when it cannot, so the host needs no port forward. Anything else
            // stays TCP, which is also the only path on a build without Steam.
            ulong steamId;
            if (NetMenuConfig.IsSteamId(_s.HostIp) && ulong.TryParse(_s.HostIp.Trim(), out steamId))
            {
                SteamLink steamLink = SteamP2P.Available ? SteamP2P.Connect(steamId) : null;
                if (steamLink != null)
                {
                    s.JoinOn(steamLink, fingerprint);
                    _session = s;
                    _hosting = false;
                    ModPackLog.Info("joining Steam " + steamId);
                    NetLinkStat.Steam++;
                    Telemetry.Event("net", "join.steam");
                    return;
                }
                string relay = _joinRelayCode;
                if (NetMenuConfig.IsRelayCode(relay)) { JoinRelay(s, fingerprint, relay); return; }
                s.Dispose();
                ModPackLog.Warn("steam connect unavailable; no remembered relay route");
                NetLinkStat.Fail++;
                _reconnectAllowed = false;
                ShowJoinFailure("Steam 连接不可用。请刷新房间列表，或请房主提供中转码后重试。");
                return;
            }
            List<string> directRoutes = DirectJoinRoutes(_s.HostIp, selected);
            if (directRoutes.Count == 0)
            {
                s.Dispose();
                ShowJoinFailure("请输入房主地址或从房间列表选择房间。");
                return;
            }
            if (directRoutes.Count > 1) s.JoinAny(directRoutes, _s.Port, fingerprint);
            else s.Join(directRoutes[0], _s.Port, fingerprint);
            _session = s;
            _hosting = false;
            ModPackLog.Info("joining " + string.Join(" -> ", directRoutes.ToArray()) + ":" + _s.Port);
            NetLinkStat.Direct++;
            Telemetry.Event("net", "join.direct", delegate(Newtonsoft.Json.Linq.JObject f)
            {
                f["addr"] = Telemetry.Scrub(directRoutes[0]);   // 只保留前两段，看得出类型
                f["port"] = _s.Port;
            });
        }

        private static bool ShouldUseCloudflare(NetLobby.Room selected, string target)
        {
            // A merged row retains its cloud signaling ticket as a fallback,
            // even when the requested target is a LAN address or relay code.
            return selected != null && selected.IsCloudflare
                && !(NetMenuConfig.IsRelayCode(selected.Relay)
                    && string.Equals(selected.Relay, target, StringComparison.OrdinalIgnoreCase))
                && !NetMenuConfig.ValidIp(target == null ? "" : target.Trim());
        }

        internal static List<string> DirectJoinRoutes(string preferred, NetLobby.Room selected)
        {
            var routes = new List<string>();
            if (!string.IsNullOrWhiteSpace(preferred)) routes.Add(preferred.Trim());
            if (selected != null)
            {
                if (selected.DirectRoutes != null)
                    for (int i = 0; i < selected.DirectRoutes.Count; i++)
                        AddDirectRoute(routes, selected.DirectRoutes[i]);
                AddDirectRoute(routes, selected.Ip);
            }
            return routes;
        }

        private static void AddDirectRoute(List<string> routes, string address)
        {
            if (routes.Count >= 8 || string.IsNullOrWhiteSpace(address)) return;
            string clean = address.Trim();
            if (!routes.Contains(clean)) routes.Add(clean);
        }

        private static void JoinRelay(NetSession session, int fingerprint, string code)
        {
            List<string> urls = MenuInject.LobbyUrls();
            urls.RemoveAll(NetLobby.IsCloudflareUrl);
            NetLobby.Room selected = NetMenuConfig.SelectedRoomFor(_s.HostIp, _s.Port);
            int generation = _roomGeneration;
            NetLobby.Room hints = _reconnectAllowed ? null : selected;
            _session = session; _hosting = false;
            ModPackHud.SetNetLine("正在连接房主的中转房间…");
            bool queued = QueueLobbyWork(delegate
            {
                Func<bool> cancelled = delegate
                {
                    return System.Threading.Volatile.Read(ref _roomGeneration) != generation
                        || !ReferenceEquals(_session, session);
                };
                bool tried = false, noSeats = false, noHost = false; string relayError = "";
                NetLink best = null;
                string endpoint = "";
                float bestMs = float.MaxValue;
                int measurements = 0;
                Func<bool> hasTunnel = () => best != null && best.Connected;
                foreach (RelayCandidate target in RankRelayHosts(code, urls, hints, cancelled, hasTunnel))
                {
                    if (cancelled()) return;
                    string host, scheme; int port;
                    if (!ParseLobbyEndpoint(target.Url, out host, out port, out scheme)) continue;
                    tried = true;
                    string error;
                    NetLink link = NetLink.TunnelSync(host, port,
                        "CONNECT /relay?room=" + code + "&role=guest HTTP/1.1", hasTunnel() ? 600 : 2500, out error, cancelled);
                    if (link != null)
                    {
                        if (!TrackPendingRelayLink(link, generation, session))
                        {
                            link.Dispose();
                            return;
                        }
                        float ms = float.MaxValue;
                        if (target.CompareGameRtt && measurements < RelayMaxLobbies)
                        {
                            measurements++;
                            ms = link.MeasureRelay(cancelled);
                        }
                        if (link.Connected && (!hasTunnel() || ms < bestMs))
                        {
                            if (best != null && TakePendingRelayLink(best)) best.Dispose();
                            best = link;
                            bestMs = ms;
                            endpoint = host + ":" + port;
                        }
                        else if (TakePendingRelayLink(link)) link.Dispose();
                    }
                    else
                    {
                        noSeats |= error != null && error.Contains("404 no host waiting");
                        noHost |= error != null && error.Contains("404 room has no host");
                        relayError += (relayError.Length == 0 ? "" : "；") + host + ": " + (error ?? "连不上");
                    }
                    // Keep 20 ms of headroom for game processing. Don't occupy
                    // more seats once a suitable route has actually responded.
                    if (hasTunnel() && (bestMs < 80f || measurements >= RelayMaxLobbies || !target.CompareGameRtt)) break;
                }
                if (hasTunnel())
                {
                    NetPatches.Post(delegate
                    {
                        if (!TakePendingRelayLink(best)) return;
                        if (generation != _roomGeneration || !ReferenceEquals(_session, session))
                        { best.Dispose(); return; }
                        session.JoinOn(best, fingerprint);
                        NetLinkStat.Relay++;
                        ModPackLog.Info("joining relay via " + endpoint + (bestMs == float.MaxValue
                            ? " (no RTT sample)" : " probe max=" + bestMs.ToString("0.0") + "ms"));
                        ModPackHud.SetNetLine("已连上中转，正在与房主握手…");
                    });
                    return;
                }
                if (best != null && TakePendingRelayLink(best)) best.Dispose();
                NetPatches.Post(delegate
                {
                    if (generation != _roomGeneration || !ReferenceEquals(_session, session)) return;
                    if (selected != null && selected.IsCloudflare && selected.Relay == code
                        && NetLobby.ValidCode(selected.Code) && CloudflareSignalingClient.IsValidSignalEndpoint(selected.SignalUrl))
                    {
                        ModPackLog.Info("Room relay unavailable; using the same room's WebRTC fallback");
                        JoinCloudflare(session, selected, fingerprint);
                        return;
                    }
                    _session = null; session.Dispose(); NetLinkStat.Fail++;
                    string feedback = !tried ? "没有可用的中转地址，请刷新房间列表后重试。"
                        : noSeats ? "当前中转通道没有空位，稍后再试或使用 Steam 直连。"
                        : noHost ? "未找到房主的中转通道。请核对中转码，或刷新大厅后搜索房间号。"
                        : "连不上中转。请确认房间仍开放，稍后重试。";
                    if (_reconnectAllowed)
                    {
                        _reconnectAt = Time.unscaledTime + 2f * (_reconnectTries + 1);
                        _reconnectReason = feedback;
                        PushNotice(feedback, 15f);
                    }
                    else ShowJoinFailure(feedback);
                    ModPackHud.SetNetLine(_reconnectAllowed ? "中转未接通，正在等待重连。" : feedback);
                    ModPackLog.Warn("relay join failed: " + relayError);
                });
            });
            if (!queued && ReferenceEquals(_session, session))
            {
                _session = null;
                session.Dispose();
                NetLinkStat.Fail++;
                ShowJoinFailure("无法启动中转连接，请稍后重试。");
            }
        }

        private static void JoinCloudflare(NetSession session, NetLobby.Room room, int fingerprint)
        {
            int generation = _roomGeneration;
            _session = session;
            _hosting = false;
            CancelCloudflareGuest();
            var cancel = new System.Threading.CancellationTokenSource();
            lock (PendingJoinGate) _cloudflareJoinCancel = cancel;
            ModPackHud.SetNetLine("正在向 Cloudflare 大厅申请房间席位…");
            bool queued = QueueLobbyWork(delegate
            {
                // Once the POST can reserve a Worker seat, let the bounded request
                // finish so a cancelled/stale UI can still release that exact reservation.
                NetLobby.JoinResult joined = NetLobby.Join(room, cancel.Token);
                if (joined.Ok && !TrackPendingCloudflareTicket(joined.Ticket,
                        generation, session, cancel))
                {
                    NetLobby.ReleaseReservation(joined.Ticket);
                    return;
                }
                NetPatches.Post(delegate
                {
                    if (joined.Ok && !TakePendingCloudflareTicket(joined.Ticket)) return;
                    if (!CloudflareJoinCurrent(generation, session, cancel))
                    {
                        if (joined.Ok)
                            NetLobby.ReleaseReservation(joined.Ticket);
                        return;
                    }
                    if (!joined.Ok)
                    {
                        lock (PendingJoinGate)
                            if (ReferenceEquals(_cloudflareJoinCancel, cancel))
                                _cloudflareJoinCancel = null;
                        FailCloudflareJoin(session, generation, joined.Message);
                        return;
                    }
                    CloudflareWebRtcGuest guest = null;
                    try
                    {
                        guest = new CloudflareWebRtcGuest(joined.Ticket);
                        _cloudflareGuest = guest;
                        guest.Ready += delegate(WebRtcDataChannelLink link)
                        {
                            NetPatches.Post(delegate
                            {
                                if (generation != _roomGeneration || !ReferenceEquals(_session, session)
                                    || !ReferenceEquals(_cloudflareGuest, guest))
                                { link.Dispose(); return; }
                                session.JoinOn(link, fingerprint);
                                if (link.CandidateType == "relay") NetLinkStat.Relay++;
                                else NetLinkStat.Direct++;
                                string route = link.CandidateType == "relay"
                                    ? "Cloudflare 中转" : "WebRTC P2P";
                                ModPackHud.SetNetLine(route + "，正在完成联机握手…");
                                ModPackLog.Info("joined Cloudflare WebRTC via " + route);
                                Telemetry.Event("net", "join.webrtc", delegate(Newtonsoft.Json.Linq.JObject f)
                                {
                                    f["candidate"] = link.CandidateType;
                                });
                            });
                        };
                        guest.Failed += delegate(string reason)
                        {
                            NetPatches.Post(delegate
                            {
                                if (!CloudflareJoinCurrent(generation, session, cancel)
                                    || !ReferenceEquals(_cloudflareGuest, guest)) return;
                                _cloudflareGuest = null;
                                lock (PendingJoinGate)
                                    if (ReferenceEquals(_cloudflareJoinCancel, cancel))
                                        _cloudflareJoinCancel = null;
                                guest.Dispose();
                                FailCloudflareJoin(session, generation, reason);
                            });
                        };
                        if (!guest.Start())
                        {
                            _cloudflareGuest = null;
                            lock (PendingJoinGate)
                                if (ReferenceEquals(_cloudflareJoinCancel, cancel))
                                    _cloudflareJoinCancel = null;
                            guest.Dispose();
                            FailCloudflareJoin(session, generation, "Cloudflare WebRTC 未能启动。");
                            return;
                        }
                        ModPackHud.SetNetLine("正在建立 WebRTC P2P 直连；仅房间提供中转时自动尝试，否则可能加入失败…");
                    }
                    catch (Exception e)
                    {
                        if (guest != null) guest.Dispose();
                        else NetLobby.ReleaseReservation(joined.Ticket);
                        _cloudflareGuest = null;
                        lock (PendingJoinGate)
                            if (ReferenceEquals(_cloudflareJoinCancel, cancel))
                                _cloudflareJoinCancel = null;
                        FailCloudflareJoin(session, generation, "WebRTC 初始化失败：" + e.Message);
                    }
                });
            });
            if (!queued)
            {
                lock (PendingJoinGate)
                    if (ReferenceEquals(_cloudflareJoinCancel, cancel))
                        _cloudflareJoinCancel = null;
                try { cancel.Cancel(); } catch (Exception) { }
                if (ReferenceEquals(_session, session))
                    FailCloudflareJoin(session, generation,
                        "无法启动 Cloudflare 加入请求，请稍后重试。");
            }
        }

        private static void FailCloudflareJoin(NetSession session, int generation, string feedback)
        {
            if (generation != _roomGeneration || !ReferenceEquals(_session, session)) return;
            _session = null;
            session.Dispose();
            NetLinkStat.Fail++;
            ModPackLog.Warn("Cloudflare WebRTC join failed: " + feedback);
            if (_reconnectAllowed)
            {
                _reconnectAt = Time.unscaledTime + 2f * (_reconnectTries + 1);
                _reconnectReason = feedback;
                PushNotice(feedback, 15f);
                ModPackHud.SetNetLine("WebRTC 未接通，正在等待重连。");
            }
            else
            {
                ShowJoinFailure(feedback);
                ModPackHud.SetNetLine(feedback);
            }
        }

        private static void ConfirmManualRoom(NetSession session)
        {
            int generation = _roomGeneration;
            Func<bool> current = delegate
            {
                return generation == _roomGeneration && ReferenceEquals(_session, session)
                    && session.AwaitingRoomApproval && session.Phase == NetPhase.Handshaking;
            };
            if (!current()) return;
            Action cancel = delegate { if (current()) CancelConnectionOrLeave("room confirmation cancelled"); };
            string host = UiText.Clip(session.PeerName.Replace("<", "＜").Replace(">", "＞"), 24f);
            string text = "房主：" + host + "\n城市：" + session.OfferedTx + "," + session.OfferedTy
                + "\n请确认房主当前打开的是你要加入的存档。IP 和 Steam 号会重复使用，确认后才会加载对方的城市。";
            ModPackHud.SetNetLine("请确认房主和城市后加入");
            bool shown = !DecisionPanel.Active && DecisionPanel.ShowActions(text, "确认房间",
                new List<KeyValuePair<string, Action>> {
                    new KeyValuePair<string, Action>("确认加入", delegate { if (current()) session.AcceptRoomOffer(); })
                }, cancel, current);
            if (!shown && current())
            {
                Leave("room confirmation unavailable", true);
                ShowJoinFailure("无法显示房间确认。请关闭当前弹窗，再从房间列表重新加入。");
            }
        }

        private static bool TryReturnToTitleLobby(string feedback)
        {
            return !GameStarted() && !SceneSwitching() && MenuInject.ReturnToTitleLobby(feedback);
        }

        private static void ShowJoinFailure(string feedback, float seconds = 15f)
        {
            if (!TryReturnToTitleLobby(feedback)) PushNotice(feedback, seconds);
        }

        private static void CancelConnectionOrLeave(string reason)
        {
            bool titleJoining = !GameStarted() && !_hosting && (ConnectionPending || _session != null);
            Leave(reason, true);
            if (titleJoining) TryReturnToTitleLobby("已取消加入。");
        }

        private static void SetSessionCity(NetSession session)
        {
            if (_hostCityZoom == 0) return;
            int padding = 1, expeditionSize = 9;
            Type initializer = ReflectionUtil.FindType("ZenjectExtensions.Installers.GameInitializer");
            if (initializer != null)
            {
                PropertyInfo p = initializer.GetProperty("Padding", BindingFlags.Public | BindingFlags.Static);
                PropertyInfo e = initializer.GetProperty("ExpeditionSize", BindingFlags.Public | BindingFlags.Static);
                if (p != null) padding = Convert.ToInt32(p.GetValue(null, null));
                if (e != null) expeditionSize = Convert.ToInt32(e.GetValue(null, null));
            }
            session.SetCity(_hostCityTx, _hostCityTy, _hostCityZoom, padding, expeditionSize);
        }

        /// <summary>Turn an internal drop reason into something a player can act on.</summary>
        private static string PlainReason(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return "连接结束";
            string r = reason;
            if (r.IndexOf("native resident death capture unavailable", StringComparison.OrdinalIgnoreCase) >= 0)
                return "房主的居民死亡同步未就绪，请让房主检查 Mod 日志后重新开房";
            if (r.IndexOf("combat death history exceeded", StringComparison.OrdinalIgnoreCase) >= 0)
                return "本房间的居民死亡同步记录已满，请房主重新开房后再加入";
            if (r.IndexOf("could not save player identity", StringComparison.OrdinalIgnoreCase) >= 0)
                return "无法读取或保存本机玩家身份凭据，请检查本机用户数据目录的写入权限和磁盘空间，并查看 Mod 日志后重新加入";
            if (r.IndexOf("identity proof timed out", StringComparison.OrdinalIgnoreCase) >= 0)
                return "本机身份凭据处理超时，本次加入已停止；请稍后重试，若持续发生请检查本机用户数据目录并查看 Mod 日志";
            if (r.IndexOf("host identity cannot join", StringComparison.OrdinalIgnoreCase) >= 0) return "不能使用房主的身份加入房间";
            if (r.IndexOf("identity", StringComparison.OrdinalIgnoreCase) >= 0)
                return "玩家身份验证失败，本次加入已停止；请双方安装同一份 Mod 后重新加入";
            if (r.IndexOf("room confirmation", StringComparison.OrdinalIgnoreCase) >= 0)
                return "本次加入尚未确认，已停止；请重新选择房间";
            if (r.IndexOf("room changed", StringComparison.OrdinalIgnoreCase) >= 0)
                return "原房间已经结束或切换了存档，请刷新列表并重新选择房间";
            if (r.IndexOf("banned", StringComparison.OrdinalIgnoreCase) >= 0) return "你已被房主封禁，暂时不能加入这个房间";
            if (r.IndexOf("removed by host", StringComparison.OrdinalIgnoreCase) >= 0) return "你已被房主移出房间";
            if (r.IndexOf("colony restored", StringComparison.OrdinalIgnoreCase) >= 0) return "房主已交还你的旧基地，请重新加入房间";
            if (r.IndexOf("host city unavailable", StringComparison.OrdinalIgnoreCase) >= 0) return "房主的城市信息不完整，请等房主进图后重新开房";
            if (r.Equals("peer left: closing", StringComparison.OrdinalIgnoreCase) || r.Equals("closing", StringComparison.OrdinalIgnoreCase)) return "房主已关闭房间";
            if (r.IndexOf("room full", StringComparison.OrdinalIgnoreCase) >= 0) return "房间已满（最多 8 人），等空位后再加入";
            if (r.IndexOf("wrong password", StringComparison.OrdinalIgnoreCase) >= 0) return "房间密码不正确";
            if (r.IndexOf("host city load failed", StringComparison.OrdinalIgnoreCase) >= 0) return "没有成功加载房主的城市，请重新加入";
            if (r.IndexOf("world loading stalled", StringComparison.OrdinalIgnoreCase) >= 0)
                return "城市加载超时，请回主菜单后重新加入房间";
            if (r.IndexOf("world application failed", StringComparison.OrdinalIgnoreCase) >= 0)
                return "本机未能还原房主的建筑状态，请检查双方的游戏和 Mod 文件是否一致";
            if (r.IndexOf("world synchronization backlog", StringComparison.OrdinalIgnoreCase) >= 0) return "连接积压过多，世界同步已停止；请稍后重新加入房间";
            if (r.IndexOf("world synchronization could not be generated", StringComparison.OrdinalIgnoreCase) >= 0) return "房主生成世界状态失败，请让房主检查日志后重新加入";
            if (r.IndexOf("world synchronization", StringComparison.OrdinalIgnoreCase) >= 0) return "世界状态同步超时，正在重新连接原房间";
            if (r.IndexOf("version mismatch: protocol", StringComparison.OrdinalIgnoreCase) >= 0)
                return "联机协议不同：双方需要安装同一份 Mod 文件，仅版本号相同还不够";
            if (r.IndexOf("version", StringComparison.OrdinalIgnoreCase) >= 0)
                return "两边版本不同：mod 和游戏都要更新到同一个版本";
            if (r.IndexOf("handshake stalled", StringComparison.OrdinalIgnoreCase) >= 0)
                return "联机握手超时，请确认房主仍在房间内，稍后重试";
            if (r.IndexOf("no connection within", StringComparison.OrdinalIgnoreCase) >= 0)
                return "连接超时，请确认房主在线，并检查地址和网络";
            if (r.IndexOf("peer went silent", StringComparison.OrdinalIgnoreCase) >= 0)
                return "对方长时间未响应，请检查网络后重新加入";
            if (r.IndexOf("invalid message", StringComparison.OrdinalIgnoreCase) >= 0)
                return "收到的联机数据异常，请双方安装同一份 Mod 后重新加入";
            if (r.IndexOf("invalid map options", StringComparison.OrdinalIgnoreCase) >= 0)
                return "房主的地图参数无效，本次加入已停止；请房主重新加载城市后再加入";
            if (r.IndexOf("connection lost", StringComparison.OrdinalIgnoreCase) >= 0)
                return _hosting
                    ? "有客人掉线了，房间还在，等他重连"
                    : "和房主的连接断了，检查网络后回主菜单重新加入房间";
            if (r.IndexOf("could not reach", StringComparison.OrdinalIgnoreCase) >= 0)
                return "连不上对方，确认地址对、防火墙放行";
            if (r.IndexOf("different map", StringComparison.OrdinalIgnoreCase) >= 0)
                return "两边城市不一样";
            if (r.IndexOf("left by player", StringComparison.OrdinalIgnoreCase) >= 0)
                return "你主动退出了";
            if (r.IndexOf("peer left: game ended", StringComparison.OrdinalIgnoreCase) >= 0)
                return "房主已结束本局游戏";
            if (r.IndexOf("game ended", StringComparison.OrdinalIgnoreCase) >= 0)
                return "已退出本局游戏";
            return r;
        }

        /// <summary>Registry key of a live structure (its GetId), for owner lookups.</summary>
        private static string BaseKeyOf(object structure)
        {
            try
            {
                Type st = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                MethodInfo gid = st == null ? null : st.GetMethod("GetId",
                    BindingFlags.Public | BindingFlags.Instance);
                return gid == null ? null : gid.Invoke(structure, null) as string;
            }
            catch (Exception) { return null; }
        }

        private static string PublicInvite()
        {
            if (!_hosting || _s == null || !_s.LobbyEnabled) return "";
            if (!string.IsNullOrEmpty(_lobbyReg?.Code)) return _lobbyReg.Code;
            if (RelayReady()) return _relayCode;
            return SteamP2P.MyId ?? "";
        }

        private static string CurrentInvite()
        {
            if (!_hosting) return "";
            var routes = NetDiscovery.HostRoutes;
            if (_selectedInviteIp.Length != 0)
            {
                // A disappearing VPN must not silently put a different address on the clipboard.
                if (routes == null || !Array.Exists(routes, route => route.Ip == _selectedInviteIp)) return "";
                return _selectedInviteIp + ":" + _hostPort;
            }
            string code = PublicInvite();
            if (code.Length > 0) return code;
            string ip = routes == null ? _hostLanAddress : routes.Length == 0 ? "" : routes[0].Ip;
            return NetLobby.DialableIp(ip) ? ip + ":" + _hostPort : "";
        }

        internal static bool CanSwitchInvite()
        {
            if (!_hosting) return false;
            var routes = NetDiscovery.HostRoutes;
            if (routes == null) return false;
            if (routes.Length == 0) return _selectedInviteIp.Length > 0 && PublicInvite().Length > 0;
            return routes.Length > 1 || PublicInvite().Length > 0
                || _selectedInviteIp.Length > 0 && routes[0].Ip != _selectedInviteIp;
        }

        internal static void SwitchInvite()
        {
            var routes = NetDiscovery.HostRoutes;
            if (!_hosting || routes == null) return;
            bool hasPublic = PublicInvite().Length > 0;
            int index = _selectedInviteIp.Length == 0 ? (hasPublic ? -1 : 0)
                : Array.FindIndex(routes, route => route.Ip == _selectedInviteIp);
            _selectedInviteIp = index + 1 < routes.Length ? routes[index + 1].Ip
                : hasPublic || routes.Length == 0 ? "" : routes[0].Ip;
        }

        internal static string PendingInviteLabel()
        {
            if (_selectedInviteIp.Length > 0) return "所选网卡已断开";
            var routes = NetDiscovery.HostRoutes;
            if (routes != null && routes.Length == 0 && _s != null && !_s.LobbyEnabled)
                return "暂未找到本机 IPv4\nTCP 端口 " + _hostPort;
            return "邀请准备中";
        }

        private static string PlayerLabelForRoom()
        {
            if (_s != null && NetLobby.ValidRoomName(_s.RoomName)) return _s.RoomName.Trim();
            if (_s == null || string.IsNullOrWhiteSpace(_s.PlayerName)) return "IFZ 房间";
            const string suffix = " 的房间";
            string name = NetPeerRegistry.NormalizeName(_s.PlayerName);
            int length = Math.Min(name.Length, NetLobby.MaxNameLength - suffix.Length);
            if (char.IsHighSurrogate(name[length - 1])) length--;
            return name.Substring(0, length).TrimEnd() + suffix;
        }

        private static string CityName()
        {
            int tx, ty, zoom;
            return ReadCityCoordinate(out tx, out ty, out zoom) ? tx + "," + ty : "";
        }

        /// <summary>Read the loaded city's tile coordinate (Tx/Ty/Zoom) by reflection.</summary>
        private static bool ReadCityCoordinate(out int tx, out int ty, out int zoom)
        {
            tx = ty = zoom = 0;
            try
            {
                Type map = ReflectionUtil.FindType("MapEssentials.Map")
                           ?? ReflectionUtil.FindType("Gameplay.Map");
                if (map == null) return false;
                PropertyInfo coord = map.GetProperty("Coordinate",
                    BindingFlags.Public | BindingFlags.Static);
                object c = coord == null ? null : coord.GetValue(null, null);
                if (c == null) return false;
                Type ct = c.GetType();
                PropertyInfo px = ct.GetProperty("Tx", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo py = ct.GetProperty("Ty", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo pz = ct.GetProperty("Zoom", BindingFlags.Public | BindingFlags.Instance);
                if (px == null || py == null) return false;
                tx = (int)px.GetValue(c, null);
                ty = (int)py.GetValue(c, null);
                zoom = pz == null ? 0 : (int)pz.GetValue(c, null);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// The host told us which city the world lives in. If we are still on the main menu
        /// (or loaded a different city), load the host's city now. When it finishes the
        /// fingerprint will match and the already-open session stays alive.
        /// </summary>
        private static void OnHostCityOffered(NetSession s)
        {
            if (s == null || !ReferenceEquals(_session, s) || !s.CityOffered
                || s.AwaitingRoomApproval || s.Phase != NetPhase.Handshaking && !s.Active) return;
            if (_guestCityLoad != null && ReferenceEquals(_guestCityLoad.Session, s)) return;
            _guestReadySent = false;
            _guestCityLoad = new GuestCityLoad { Session = s, QueuedAt = Time.unscaledTime };
            PushStatus("正在加载房主的城市，请稍等…", CityLoadTimeout);
            ServiceGuestCityLoad();
        }

        private static void ServiceGuestCityLoad()
        {
            GuestCityLoad load = _guestCityLoad;
            if (!GameStarted() && NativeMount.MainMenuActive()
                && (load != null && load.Started || _guestScenePending))
            {
                // Native loading can fail back to Main without initializing the Game
                // scene. That scene no longer needs quarantine or a retained session.
                Leave("host city load failed", true);
                ShowJoinFailure("房主城市加载已中止。请重新选择房间加入；仍失败时查看联机自检。", 20f);
                return;
            }
            if (load == null)
            {
                if (_guestScenePending && GameStarted() && !SceneSwitching())
                {
                    _guestScenePending = false;
                    if (_guestRecovery && _session == null && !_reconnectAllowed)
                        PushStatus("加入已停止，当前城市已暂停。请回主菜单重新加入。", 30f);
                }
                return;
            }
            NetSession s = load.Session;
            if (!ReferenceEquals(_session, s))
            { _guestCityLoad = null; return; }
            // Keep the native-load ownership until the posted disconnect callback has
            // captured it. Dropping it here would briefly enable solo simulation.
            if (s.Phase == NetPhase.Idle || s.Phase == NetPhase.Dropped) return;
            if (!load.Requested)
            {
                // The native loader silently refuses while a preceding transition is active.
                if (SceneSwitching())
                {
                    if (Time.unscaledTime - load.QueuedAt > CityTransitionTimeout)
                        StopGuestCityLoad("previous scene transition stalled");
                    return;
                }
                load.Requested = true; load.RequestedAt = Time.unscaledTime;
                DecisionPanel.OnSceneChanging();
                ModPackLog.Info("auto-loading host city " + s.OfferedTx + ","
                    + s.OfferedTy + "@" + s.OfferedZoom + " padding=" + s.OfferedPadding
                    + " expedition=" + s.OfferedExpeditionSize);
                bool invoked = LoadCity(s.OfferedTx, s.OfferedTy, s.OfferedZoom);
                if (!ReferenceEquals(_guestCityLoad, load) || !ReferenceEquals(_session, s)) return;
                // ScenesManager sets IsSceneSwitching before its first await. Returning
                // from the void console wrapper alone does not mean the load was accepted.
                load.Started = load.Initialized || SceneSwitching();
                if (invoked && load.Started) ModPackLog.Info("host city load requested");
                else
                {
                    if (!load.Started) load.Requested = false;
                    StopGuestCityLoad(invoked ? "native loader did not start" : "native loader invocation failed");
                }
                return;
            }
            if (Time.unscaledTime - load.QueuedAt > CityLoadTimeout)
            { StopGuestCityLoad("native city load timed out"); return; }
            if (SceneSwitching()) return;
            if (!load.Initialized)
            {
                if (Time.unscaledTime - load.RequestedAt > CityStartTimeout)
                    StopGuestCityLoad("native loader did not initialize a scene");
                return;
            }
            if (!GameStarted()) return;
            int fingerprint = MapFingerprint();
            if (fingerprint == 0 || fingerprint != s.OfferedFingerprint)
            { StopGuestCityLoad("loaded map differs from host: " + fingerprint + " != " + s.OfferedFingerprint); return; }
            _guestCityLoad = null;
            PushStatus("房主的城市已加载，正在同步世界状态…", NetSession.BaselineTimeoutSec);
            ModPackLog.Info("guest city verified | fingerprint=" + fingerprint);
        }

        private static void StopGuestCityLoad(string detail)
        {
            GuestCityLoad load = _guestCityLoad;
            if (load == null || !ReferenceEquals(load.Session, _session)) return;
            // A partially loaded guest scene must not start simulating as a solo world.
            if (load.Initialized || load.Requested && SceneSwitching()) _guestRecovery = true;
            ModPackLog.Warn("host city load failed: " + detail);
            Leave("host city load failed");
            ShowJoinFailure("没能完成房主城市的加载。请回主菜单重新加入；仍失败时查看联机自检。", 20f);
        }

        /// <summary>Invoke the game's public city loader by reflection.</summary>
        private static bool LoadCity(int tx, int ty, int zoom)
        {
            try
            {
                if (SceneSwitching()) return false;
                int padding = _session == null ? 1 : _session.OfferedPadding;
                Type h = ReflectionUtil.FindType("Commands.MenuConsoleCommandsHandler");
                if (h == null) return false;
                MethodInfo m = h.GetMethod("LoadTileWithConfiguration",
                    BindingFlags.Public | BindingFlags.Static);
                if (m == null) return false;
                ParameterInfo[] ps = m.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    object def = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                    // DBNull means no metadata default (structs/refs) - use a zeroed value
                    // for value types so Invoke never sees null where a struct is required.
                    if (def == null || def is DBNull)
                        def = ps[i].ParameterType.IsValueType
                            ? Activator.CreateInstance(ps[i].ParameterType) : null;
                    args[i] = def;
                    if (ps[i].Name == "padding")
                        args[i] = padding;
                    else if (ps[i].Name == "expeditionSize")
                        args[i] = _session == null ? 9 : _session.OfferedExpeditionSize;
                }
                // Welcome carries Map.Coordinate (the grid origin). The native loader
                // accepts its center and applies (-padding,+padding) in Map.SetData.
                if (ps.Length > 0) args[0] = checked(tx + padding);
                if (ps.Length > 1) args[1] = checked(ty - padding);
                if (ps.Length > 2) args[2] = zoom;
                // offset(Vector2Int) + fromSuggested(bool) come from defaults above
                m.Invoke(null, args);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("load city failed: " + e.Message);
                return false;
            }
        }

        private static volatile SceneFlag _switching;

        internal static bool SceneSwitching()
        {
            Type type = ReflectionUtil.FindType("ZenjectExtensions.Installers.ScenesManager");
            if (type == null) return false;
            var reader = _switching;
            if (reader == null || reader.Field.DeclaringType != type)
            {
                FieldInfo field = type.GetField("IsSceneSwitching", BindingFlags.Public | BindingFlags.Static);
                if (field == null) return false;
                _switching = reader = new SceneFlag(field);
            }
            return reader.Read != null ? reader.Read() : (bool)reader.Field.GetValue(null);
        }

        // Transport-local state must never be interpreted against a later world's owners.
        public static void OnWorldInitializing()
        {
            DecisionPanel.OnSceneChanging();
            NetHorde.ResetRoomTransient(false, _hosting);
            // The guest's offered-city loader initializes a new local scene while its
            // handshake remains live. Every other world replacement ends the old room.
            bool offeredCity = !_hosting && _session != null && _guestCityLoad != null
                && ReferenceEquals(_guestCityLoad.Session, _session);
            if (offeredCity && _guestCityLoad.Requested)
            {
                _guestCityLoad.Started = _guestCityLoad.Initialized = true;
                // Clear the old world only after the game actually initializes its
                // replacement. A refused/throwing loader must leave a solo save intact.
                NetCoop.Reset(); NetCoop.Arm();
                NetBases.Reset(); NetUnits.Unbind(); NetGroups.Reset(); NetClock.Unbind();
            }
            // A transport failure cannot cancel a native async load that already started.
            // Its late SaveHandler.Init still belongs to the paused guest, not a new solo run.
            offeredCity |= _guestScenePending && _guestRecovery;
            if (!offeredCity) _guestScenePending = false;
            if (!offeredCity) NetEnding.Reset();
            if (!offeredCity && (_hosting || _session != null || _reconnectAllowed || _guestRecovery || NetServer.Running))
                Leave("game ended", true);
            else ResetRoomTransient(!offeredCity || !_guestRecovery);
            _coopSaveSessionTracked = _coopStartedNewGame = false;
            _coopInitialSaveId = "";
        }

        private static void ResetRoomTransient(bool clearInteraction = true)
        {
            NetClock.ResetRoom();
            NetAssetVision.Reset();
            NetTradeConsent.Reset();
            NetTradeProtocol.Reset();
            NetHorde.ResetRoomTransient(_guestRecovery, _hosting);
            NetCombat.Reset();
            if (_guestRecovery && !_hosting && !_guestScenePending && _guestCityLoad == null)
                NetVision.RetainGuestScene();
            else NetVision.ResetSession();
            NetGameplay.Disconnect();
            NetMirror.Reset();
            NetNative.Reset();
            _pendingOrders.Clear();
            ResetBuildingRetries();
            if (clearInteraction)
            {
                _tradeCursor = "";
                NetChat.Reset();
                NetMenus.ResetRoom();
            }
            NetPredict.Reset(); NetView.Reset(); NetMenus.Close();
            NetStructureOrders.Reset();
            NetConstructionOrders.Reset();
            NetLoot.Reset();
            NetPower.ResetTransport();
            NetAreaWorks.ResetTransport();
            NetVehicleRepairs.ResetTransport();
            _delta.Clear();
            _lastSnapshot = _baseSnapshot = null; _syncSeeded = false; _syncUrgent = false; _carriedOps.Clear();
            _syncClock = _combatClock = _slowClock = _sinceDelta = 0f;
            _unitClock = _groupClock = _deltaClock = _hordeClock = 0f;
            _warClock = _eventClock = -1f;
            _lastSlowByOwner.Clear(); _lastSlowFullByOwner.Clear();
            _rosterBaseRevision = _rosterOwnershipRevision = -1;
            _food = _ammo = _wood = 0; _hqX = _hqZ = 0f; _hasHq = _purseSeen = false;
            _guestStock = null; _guestStockOwner = null;
            _remoteTradeLine = _remoteWarLine = _remoteSiegeLine = null;
            NetEnding.ResetTransport();
            _lastHudText = null; _diagOpen = _endingOpen = false;
        }

        private static void HoldGuestWorld()
        {
            if (!GameStarted()) return;
            if (!NetFreeze.Bound) NetFreeze.Bind();
            if (!NetFreeze.Frozen) NetFreeze.Freeze();
            NetFreeze.Guard();
        }

        private static bool GuestSceneLoading()
        {
            return !_hosting && !NativeMount.MainMenuActive() && (_guestCityLoad != null && _guestCityLoad.Started
                || _guestScenePending && (!GameStarted() || SceneSwitching()));
        }

        /// <summary>退出房间；玩家主动离开时不自动重连。</summary>
        private static void Leave(string reason, bool byPlayer = false, bool shutdown = false)
        {
            bool dropped = IsDrop(reason);
            bool showRetry = dropped && !byPlayer && !_hosting && !GameStarted() && NetMenus.PanelOpen;
            bool guestSceneLoading = GuestSceneLoading();
            bool guestCopy = _guestRecovery || !_hosting && (_guestReadySent
                || _guestCityLoad != null && _guestCityLoad.Started);
            _guestRecovery = !shutdown && guestCopy && (!byPlayer || guestSceneLoading)
                && reason != "mod reloading" && reason != "game ended";
            _guestScenePending = !shutdown && _guestRecovery && guestSceneLoading;
            if (shutdown)
            {
                _guestCityLoad = null;
                _reconnectAllowed = false;
                _retryRelayNext = false;
                _reconnectReason = "";
            }
            if (_guestScenePending && _guestCityLoad != null)
                _guestSceneDeadline = _guestCityLoad.QueuedAt + CityLoadTimeout;
            bool wasHost = _hosting;
            bool retrying = _reconnectAllowed;
            bool transportCleared = false;
            try
            {
            NetSession closingSession = _session;
            if (closingSession != null)
                closingSession.Disconnect(reason ?? "closing", !shutdown);
            unchecked { _roomGeneration++; }
            CancelPendingSession(shutdown);
            _selectedInviteIp = _hostLanAddress = "";
            _hostPort = 0;
            _hostBaseRetryAt = 0f;
            _guestCityLoad = null;
            _notice = ""; _noticeUntil = 0f;
            _nativeSavesInProgress = 0;
            _guestReadySent = false;
            NetHeadquarters.Reset();
            ResetRoomTransient(byPlayer || !dropped);
            if (!shutdown && _guestRecovery) HoldGuestWorld(); else NetFreeze.Thaw();
            _roomId = "";
            if (byPlayer || !dropped)
            {
                _retryRelayNext = false;
                _joinWorldId = _joinRoomId = _joinRelayCode = "";
                NetMenuConfig.ClearLobbySelection();
            }
            // A host with no guest yet has _session == null but the beacon and the lobby
            // lease are already live. The old early return skipped every cleanup below,
            // leaving a ghost room in the lobby and never resetting the ending.
            if (!shutdown && _session == null && _hostSessions.Count == 0 && !_hosting
                && _lobbyReg == null && _lobbyLeases.Count == 0
                && _cloudflareHosts.Count == 0 && _relaySeats.Count == 0
                && !NetServer.Running)
            {
                NetDiscovery.StopBeacon();
                NetLobby.StopHeartbeat();
                if (byPlayer || !dropped)
                {
                    _reconnectAllowed = false;
                    _reconnectReason = "";
                }
                transportCleared = true;
                return;
            }
            // The host can be alone: _hosting is true while no guest ever connected, so
            // _session is null here. Disposing it unconditionally threw and aborted the
            // rest of the teardown (including the mod-reload path).
            if (_session != null)
            {
                if (shutdown) _session.DisposeNow(reason ?? "closing");
                else _session.Dispose();
            }
            for (int i = 0; i < _hostSessions.Count; i++)
                if (!ReferenceEquals(_hostSessions[i], _session))
                {
                    if (shutdown) _hostSessions[i].DisposeNow(reason ?? "closing");
                    else _hostSessions[i].Dispose();
                }
            _hostSessions.Clear();
            Array.Clear(_hostSessionSnapshot, 0, _hostSessionSnapshot.Length);
            _session = null;
            _hosting = false;
            _lastSlowByOwner.Clear();
            _lastSlowFullByOwner.Clear();
            NetHorde.OnWaveSpawned = null;
            NetHorde.Uninstall(); NetHorde.Reset();
            _hordeClock = 0f;
            NetInputGuard.Uninstall();
            if (!shutdown && _guestRecovery) NetInputGuard.Install();
            NetNative.Uninstall();
            LocalOrders = 0;
            _delta.Clear();
            _lastHudText = null;
            NetDiscovery.StopBeacon();
            LobbyUnregister(shutdown, shutdown);  // 大厅里也下架，别留搜得到却连不上的幽灵房间
            NetServer.Stop(shutdown ? 0 : 1000); // stop accepting new TCP guests
            CloseRelay(shutdown);       // 房主预留的座位隧道一起关掉
            SteamP2P.Reset();          // and forget every Steam peer
            NetRoom.Reset();            // every guest socket is gone with the session
            NetPeerRegistry.DeactivateAll(); // connections end; colony identities remain with their owners
            _awaySeats.Clear();        // 宽限计时也跟着房间一起结束
            NetAdmin.Save(AssetDir());  // moderation outlives the session
            _pendingSession = null;
            _rosterBaseRevision = -1;
            _rosterOwnershipRevision = -1;
            NetPerf.ReportToTelemetry("close");
            NetPerf.Reset();
            transportCleared = true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("session cleanup failed: " + e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                if (!transportCleared) CloseSessionTransport(shutdown, shutdown);
            }
            NativePanelInject.SetLine("");
            _detachedNotice = "联机已断开：" + PlainReason(reason);
            _detachedUntil = Time.unscaledTime + 12f;
            ModPackLog.Info("session closed: " + reason);
            // 客人被网络断掉时自动重连；主动退出、换图、mod 重载都不重连。
            bool guestSession = !wasHost && _s != null && !string.IsNullOrEmpty(_s.HostIp);
            if (!shutdown && guestSession && !byPlayer && dropped)
            {
                _reconnectAllowed = true;
                if (!retrying) _reconnectTries = 0;
                _reconnectAt = Time.unscaledTime + 2f * (_reconnectTries + 1);
                _reconnectReason = PlainReason(reason);
                ModPackHud.SetNetLine(_guestScenePending ? LoadingBeforeReconnect
                    : "断线了（" + _reconnectReason + "），正在自动重连…");
                ModPackLog.Info("reconnect armed | tries=" + _reconnectTries);
                if (showRetry) NetMenus.Open();
            }
            else
            {
                _reconnectAllowed = false;
                _reconnectReason = "";
            }
        }

        private static void CloseSessionTransport(bool waitForRelease = false, bool shutdown = false)
        {
            if (shutdown)
            {
                _guestRecovery = false;
                _guestScenePending = false;
                _guestCityLoad = null;
                _reconnectAllowed = false;
                _retryRelayNext = false;
                _reconnectReason = "";
            }
            unchecked { _roomGeneration++; }
            CancelPendingSession(shutdown);
            NetSession primary = _session;
            NetSession[] hosts = _hostSessions.ToArray();
            _session = null;
            _hostSessions.Clear();
            Array.Clear(_hostSessionSnapshot, 0, _hostSessionSnapshot.Length);
            _hosting = false;
            _pendingSession = null;
            TryTransportCleanup("primary session", delegate
            {
                if (primary == null) return;
                if (shutdown) primary.DisposeNow("closing");
                else primary.Dispose();
            });
            TryTransportCleanup("host sessions", delegate
            {
                for (int i = 0; i < hosts.Length; i++)
                {
                    NetSession session = hosts[i];
                    if (session == null || ReferenceEquals(session, primary)) continue;
                    try
                    {
                        if (shutdown) session.DisposeNow("closing");
                        else session.Dispose();
                    }
                    catch (Exception e)
                    {
                        ModPackLog.Warn("host session disposal failed: " + e.GetType().Name
                                        + ": " + e.Message);
                    }
                }
            });
            TryTransportCleanup("horde hooks", delegate
            {
                NetHorde.OnWaveSpawned = null;
                NetHorde.Uninstall();
                NetHorde.Reset();
                _hordeClock = 0f;
            });
            TryTransportCleanup("input guard", delegate
            {
                NetInputGuard.Uninstall();
                if (!shutdown && _guestRecovery) NetInputGuard.Install();
            });
            TryTransportCleanup("native build hooks", NetNative.Uninstall);
            LocalOrders = 0;
            _delta.Clear();
            _lastHudText = null;
            TryTransportCleanup("discovery", NetDiscovery.StopBeacon);
            TryTransportCleanup("self test", NetSelfTest.Cancel);
            TryTransportCleanup("lobby lease", delegate { LobbyUnregister(waitForRelease, shutdown); });
            TryTransportCleanup("tcp listener", delegate { NetServer.Stop(shutdown ? 0 : 1000); });
            TryTransportCleanup("relay seats", delegate { CloseRelay(shutdown); });
            TryTransportCleanup("steam links", SteamP2P.Reset);
            TryTransportCleanup("room index", NetRoom.Reset);
            TryTransportCleanup("peer presence", NetPeerRegistry.DeactivateAll);
            _awaySeats.Clear();
            _rosterBaseRevision = _rosterOwnershipRevision = -1;
            NetPerf.ReportToTelemetry("close");
            NetPerf.Reset();
            TryTransportCleanup("moderation state", delegate { NetAdmin.Save(AssetDir()); });
            TryTransportCleanup("native panel", delegate { NativePanelInject.SetLine(""); });
            TryTransportCleanup("world gate", delegate
            {
                if (!shutdown && _guestRecovery) HoldGuestWorld(); else NetFreeze.Thaw();
            });
        }

        private static void TryTransportCleanup(string name, Action cleanup)
        {
            try { cleanup(); }
            catch (Exception e)
            {
                ModPackLog.Warn("session cleanup step failed: " + name + " | "
                                + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void Wire(NetSession s)
        {
            if (s.Role == NetRole.Host)
            {
                s.WorldId = NetCoop.WorldId; s.RoomId = _roomId; s.RelayCode = _relayCode;
                s.AdmissionCheck = delegate { return NetCombat.HostAdmissionRefusal; };
            }
            else
            {
                string retainedWorld = _guestRecovery ? _joinWorldId : "";
                string retainedRoom = _guestRecovery ? _joinRoomId : "";
                s.CanReuseWorld = delegate
                {
                    return ReferenceEquals(_session, s) && _guestRecovery && _guestCityLoad == null && !(_guestScenePending && (!GameStarted() || SceneSwitching()))
                        && !string.IsNullOrEmpty(retainedWorld) && !string.IsNullOrEmpty(retainedRoom)
                        && retainedWorld == s.WorldId && retainedRoom == s.RoomId
                        && GameStarted() && !SceneSwitching() && MapFingerprint() == s.OfferedFingerprint;
                };
            }
            s.PlayerLabelSource = delegate
            {
                return _s != null && !string.IsNullOrWhiteSpace(_s.PlayerName)
                    ? _s.PlayerName.Trim() : s.Role == NetRole.Host ? "房主" : "玩家";
            };
            s.BanCheck = NetAdmin.IsBanned;
            if (s.Role == NetRole.Host)
                s.AuthenticatedSeatFor = delegate(string name, string legacy, string publicKey, string steamRemote)
                {
                    foreach (NetPeer peer in NetPeerRegistry.Peers)
                    {
                        if (peer.AuthVersion != 1 || peer.PublicKey != publicKey) continue;
                        if (peer.Owner == "p0" || NetAdmin.IsBanned(peer.SteamId ?? "", name)) return null;
                    }
                    NetPeer admitted = NetPeerRegistry.JoinAuthenticated(name, legacy, publicKey, steamRemote);
                    if (admitted == null) return null;
                    s.PeerSteamId = admitted.SteamId ?? "";
                    return admitted.Owner;
                };
            s.OnActivated += delegate
            {
                ModPackLog.Info("peer joined: " + s.PeerName);
                // A config panel left open over the game would block the view. Hide it once
                // the link is live; the menu button reopens it on return to the main menu.
                try
                {
                    Type mi = ReflectionUtil.FindType("IFZ.ModPack.MenuInject");
                    MethodInfo hide = mi == null ? null
                        : mi.GetMethod("Hide", BindingFlags.Public | BindingFlags.Static);
                    if (hide != null) hide.Invoke(null, null);
                }
                catch (Exception) { }
                if (_hosting)
                {
                    // The seat was taken during Hello, because Welcome has to tell the guest
                    // which owner id it is. Here we only bind the socket to that seat.
                    string owner = s.MyOwner;
                    // 他回来了：撤掉宽限计时，基地和停战本来就没动过。
                    if (!string.IsNullOrEmpty(owner) && _awaySeats.Remove(owner))
                        ModPackLog.Info("seat " + owner + " reconnected inside the grace window");
                    if (string.IsNullOrEmpty(owner))
                    {
                        // No seat left: tell the peer why instead of leaving it hanging.
                        PushNotice("房间已满（" + NetPeerRegistry.MaxPeers + " 人）", 8f);
                        s.SendChat("房间已满");
                        ModPackLog.Warn("guest refused: room full");
                        return;
                    }
                    NetSession previous = NetRoom.SessionOf(owner);
                    if (previous != null && !ReferenceEquals(previous, s))
                    {
                        _hostSessions.Remove(previous);
                        previous.Dispose();
                        if (ReferenceEquals(_session, previous)) _session = s;
                    }
                    NetRoom.Add(owner, s);
                    if (_nativeSavesInProgress > 0) s.SendSaveNotice(true);
                    ModPackLog.Info("seated " + owner + " as " + s.PeerName);
                    // A second join must not clear another guest's in-flight roster or group baseline.
                    if (!NetUnits.Bound) NetUnits.Bind();
                    if (!NetGroups.Bound) NetGroups.Bind();
                    if (!NetCombat.Bound) NetCombat.Bind();
                    RegisterHostBase();
                    // The scene is not ready yet. Its WorldReady request owns the full
                    // baseline, avoiding stale early packets and a duplicate transfer.
                    BroadcastRoster();
                    // we roll the waves and report them; the guest rebuilds them exactly
                    NetHorde.OnWaveSpawned = delegate(WaveState wave)
                    {
                        NetRoom.Broadcast(NetCmd.EncWave(wave));
                    };
                    if (!NetHorde.HostHook) NetHorde.Install(true);
                }
                else
                {
                    if (_guestCityLoad == null)
                        PushStatus("已连接房主，正在恢复世界状态…", NetSession.BaselineTimeoutSec);
                    _joinWorldId = s.WorldId; _joinRoomId = s.RoomId;
                    if (NetMenuConfig.IsRelayCode(s.RelayCode)) _joinRelayCode = s.RelayCode;
                    NetHeadquarters.Reset();
                    NetLoot.Reset();
                    _guestReadySent = false;
                    // Welcome carried our seat id; without it every attribution on this
                    // machine would fall back to "guest" and three players would collide.
                    string mine = s.MyOwner;
                    if (!string.IsNullOrEmpty(mine)) _mySeat = mine;
                    // the guest runs on the host's clock - that is what gives it native
                    // walking, attacks and day/night. Only if the clock cannot be driven
                    // do we fall back to stopping the copy outright.
                    NetFreeze.Bind();
                    if (!NetClock.Bound && !NetFreeze.Freeze())
                        ModPackLog.Warn("guest clock unavailable: " + NetClock.Unavailable);
                    // the game's own build menu: the player places, we forward the order
                    if (!NetNative.Install())
                        ModPackLog.Warn("native build menu unavailable: " + NetNative.Unavailable);
                    NetInputGuard.Install();
                    // the guest stops rolling its own attack and rebuilds the host's
                    NetHorde.Install(false);
                    if (NetHorde.Installed) NetHorde.Suppress();
                }
            };
            s.OnWorldReady += delegate
            {
                if (!_hosting || !s.Active) return;
                string refusal = NetCombat.HostAdmissionRefusal;
                if (refusal != null) { s.RefuseAdmission(refusal); return; }
                SendInitialState(s);
                ModPackLog.Info("guest world baseline resent | seat=" + s.MyOwner);
            };
            s.ApplyPendingWorld = dt => !_hosting && ReferenceEquals(_session, s) && RetryBuildings(dt);
            s.OnBaselineReady += delegate
            {
                if (_hosting || !ReferenceEquals(_session, s)) return;
                NetBuild.CompleteReplicaBaseline();
                NetHorde.CompleteBaseline();
                _guestRecovery = false;
                if (NetClock.Bound) { NetFreeze.Thaw(); NetClock.Apply(); }
                NetHeadquarters.WorldReady();
                ModPackLog.Info("guest world baseline complete | seat=" + s.MyOwner);
                if (!_reconnectAllowed)
                    PushStatus(NetBases.Of(_mySeat) != null && NetBases.Of(_mySeat).Alive
                        ? "已同步房主的城市，已恢复你的基地。"
                        : "已同步房主的城市。请在联机界面选择你的总部。", 12f);
            };
            s.OnChat += delegate(string line, int submission)
            {
                if (!_hosting)
                {
                    if (!ReferenceEquals(_session, s)) return;
                    NetChat.Receive(line);
                    NetView.ShowChat(line);
                    return;
                }
                if (!ReferenceEquals(NetRoom.SessionOf(s.MyOwner), s)) return;
                string formatted, reason;
                if (!NetChat.TryAccept(s.MyOwner, s.PeerName, line,
                                       UnityEngine.Time.unscaledTime, out formatted, out reason))
                {
                    if (submission > 0) s.SendChatReceipt(submission, false, reason);
                    else s.SendChat("聊天未发送：" + reason);
                    return;
                }
                NetRoom.Broadcast(new NetMessage(NetMsg.Chat,
                    new NetWriter().Text(formatted).Build()));
                NetView.ShowChat(formatted);
                if (submission > 0) s.SendChatReceipt(submission, true, null);
            };
            s.OnChatReceipt += delegate(int submission, bool accepted, string reason)
            {
                if (!_hosting && ReferenceEquals(_session, s))
                    NetMenus.AcknowledgeChat(submission, accepted, reason);
            };
            s.OnDelta += delegate(NetMessage m)
            {
                _delta.ApplyDelta(m);
                _sinceDelta = 0f;      // restart the interpolation window
            };
            s.OnBuildings += delegate(NetMessage message)
            {
                if (!_hosting && ReferenceEquals(_session, s)) ApplyBuildings(message);
            };
            s.OnStructureState += delegate(NetMessage message)
            {
                if (!_hosting && ReferenceEquals(_session, s)) NetStructureOrders.Receive(message);
            };
            s.OnNativeTaskState += delegate(NetMessage message)
            {
                if (_hosting || !ReferenceEquals(_session, s)) return;
                if (message.Type == NetMsg.AreaWorkState) NetAreaWorks.Receive(message.Payload);
                else if (message.Type == NetMsg.VehicleState) NetVehicleRepairs.Receive(message);
                else if (message.Type == NetMsg.ConstructionState) NetConstructionOrders.Receive(message);
                else if (message.Type == NetMsg.LootState && s.WorldSynchronized)
                    NetLoot.Receive(message, _mySeat, GameBridge.Resolve("Gameplay.GameResources.ResourcesController"));
                else if (message.Type == NetMsg.PowerState) NetPower.Receive(message);
            };
            s.OnTradeState += delegate(NetMessage message)
            {
                if (_hosting || !ReferenceEquals(_session, s)) return;
                string notice = NetTradeProtocol.Receive(message, _mySeat);
                NetMenus.SynchronizeTasks(true);
                if (!string.IsNullOrEmpty(notice)) PushNotice(notice, 12f);
            };
            // The roster is what lets a guest name other players, know which squad belongs
            // to whom, and express a truce with a third seat. Without it every guest sees
            // one anonymous "对手".
            s.OnEvent += delegate(NetMessage m) { NetEvents.Apply(m); };
            s.OnEnding += delegate(NetMessage m)
            {
                if (_hosting || !ReferenceEquals(_session, s)) return;
                // 1.3.0 起房主不再发这条，留着只为兼容旧房间的收尾消息：只更新战绩，
                // 不弹页面——结局页归原版。
                NetEnding.Apply(m);
            };
            s.OnReportState += delegate(NetMessage m)
            {
                if (_hosting || !ReferenceEquals(_session, s)) return;
                NetEnding.ApplyReport(m);
            };
            s.OnSightState += delegate(NetMessage message)
            {
                if (!_hosting && ReferenceEquals(_session, s)) NetVision.Receive(message);
            };
            s.OnAssetSight += delegate(NetMessage message)
            {
                if (!_hosting && ReferenceEquals(_session, s)) NetAssetVision.ReceiveSight(message);
            };
            s.OnRoster += delegate(NetMessage m)
            {
                NetCmd.RoomState room = NetCmd.DecRoster(m.Payload);
                NetPeerRegistry.ApplyRoster(room.Seats);
                NetPact.ImportPairs(room.Pacts);
                if (room.HasAlliances) NetPact.ImportAlliances(room.Alliances, room.AllianceOffers);
                if (room.HasStructures) NetCoop.ImportStructureOwners(room.Structures);
                if (room.HasBases)
                {
                    NetBases.Import(room.Bases);
                    NetHeadquarters.RosterReceived();
                }
                if (room.HasStructures && room.HasBases) NetVision.ReceiveStructureRoster(room);
                ModPackLog.Info("roster: " + NetPeerRegistry.Line()
                                + " | pacts=" + NetPact.PairCount);
            };
            s.BeginMovement = delegate(byte kind)
            {
                if (kind == NetMsg.Groups) NetGroups.BeginMovementBatch();
                else NetUnits.BeginMovementBatch();
            };
            s.EndMovement = delegate(byte kind, bool apply)
            {
                if (kind == NetMsg.Groups) NetGroups.EndMovementBatch(apply);
                else NetUnits.EndMovementBatch(apply);
            };
            s.OnUnits += delegate(NetMessage m)
            {
                List<UnitState> units = NetCmd.DecUnits(m.Payload);
                if (m.FastSequence != 0U)
                {
                    for (int i = 0; i < units.Count; i++)
                        if (units[i] != null)
                        {
                            units[i].FastSequence = m.FastSequence;
                            units[i].FastTimestamp = m.FastTimestamp;
                        }
                }
                else if (m.FastWatermark != 0U)
                    for (int j = 0; j < units.Count; j++)
                        if (units[j] != null) units[j].FastWatermark = m.FastWatermark;
                NetUnits.Apply(units);
            };
            s.OnCombat += delegate(NetMessage m) { NetCombat.Apply(NetCmd.DecCombat(m.Payload)); };
            s.OnGameplayState += delegate(NetMessage m)
            { if (!_hosting && ReferenceEquals(_session, s)) NetGameplay.Apply(m.Payload); };
            s.OnPersonState += delegate(NetMessage m)
            { if (!_hosting && ReferenceEquals(_session, s)) NetGameplay.ApplyPerson(m.Payload); };
            s.OnGroups += delegate(NetMessage m)
            {
                NetHorde.ApplyPhysicalGroupsWithOrder(m.Payload, m.FastSequence,
                    m.FastTimestamp, m.FastWatermark);
            };
            s.OnWave += delegate(NetMessage m) { NetHorde.ApplyWaveMessage(m); };
            s.OnSnapshot += delegate(NetMessage m)
            {
                if (m.Type == NetMsg.Snapshot) _delta.ApplySnapshot(m);
                else if (m.Type == NetMsg.SaveNotice)
                {
                    // Only the "begin" half is worth a line; the end would be noise.
                    try
                    {
                        NetReader r = new NetReader(m.Payload);
                        if (r.Bool()) PushNotice("房主正在存档，世界会停顿一下…", 4f);
                    }
                    catch (Exception) { }
                }
            };
            s.OnClock += delegate(NetMessage m)
            {
                if (!_hosting && ReferenceEquals(_session, s)) NetClock.Receive(m, s.RttMs);
            };
            s.OnSlowState += delegate(NetMessage m) { ApplySlowState(m); };
            s.OnCommand += delegate(NetMessage m)
            {
                // A command belongs to the seat that sent it. Enter that colony for the
                // duration of the call so spending, building and recruiting hit the right
                // purse - and leave the context in a finally, because a leaked context
                // would charge the next player's supplies.
                string owner = NetRoom.OwnerOf(s);
                NetPeer peer = NetPeerRegistry.Of(owner);
                if (!_hosting || !s.Active || peer == null || !peer.Active) return;
                if (!s.WorldSynchronized || GameplayPersistence.NativeLoadInProgress || SceneSwitching())
                {
                    ushort request = m.Payload != null && m.Payload.Length >= 2
                        ? new NetReader(m.Payload).U16() : (ushort)0;
                    s.SendTo(NetCmd.EncResult(request, false, "世界正在同步，请完成加载后再操作"));
                    return;
                }
                if (_nativeSavesInProgress != 0 || GameplayPersistence.NativeSaveInProgress)
                {
                    ushort request = m.Payload != null && m.Payload.Length >= 2
                        ? new NetReader(m.Payload).U16() : (ushort)0;
                    s.SendTo(NetCmd.EncResult(request, false, "房主正在存档，暂时不能更改资源或世界状态"));
                    return;
                }
                NetMessage result;
                long dispatched = System.Diagnostics.Stopwatch.GetTimestamp();
                if (m.ReceivedAt > 0 && m.ReceivedAt <= dispatched)
                    s.OrderQueueTimes.Record((dispatched - m.ReceivedAt) * 1000d / System.Diagnostics.Stopwatch.Frequency);
                NetTradeConsent.OfferSnapshot tradeOffer = DecisionOffer(m, owner);
                NetCoop.Enter(owner);
                try { result = NetCmd.Execute(m, BuildEnv()); }
                finally { NetCoop.Exit(); }
                // Once committed, queue the result before the roster it triggers. A roster
                // at the head of the guest inbox must wait for the next full world tick.
                s.SendTo(result);
                byte kind = NetCmd.KindOf(m.Payload);
                if (CommandAccepted(result))
                {
                    if (MayChangeBuildings(kind)) RequestUrgentBuildingSync();
                    if (kind == NetCmd.TruceSeat || kind == NetCmd.ClaimBase
                        || kind == NetCmd.OfferAlliance || kind == NetCmd.AcceptAlliance
                        || kind == NetCmd.LeaveAlliance) BroadcastRoster();
                }
                NotifyTradeDecision(tradeOffer, m, result);
                if (m.ReceivedAt != 0 && ModPackLog.Verbose && m.Payload.Length >= 2)
                {
                    double scale = 1000d / System.Diagnostics.Stopwatch.Frequency;
                    ModPackLog.VerboseInfo("order host id=" + new NetReader(m.Payload).U16()
                        + " queue=" + ((dispatched - m.ReceivedAt) * scale).ToString("0.0")
                        + "ms handling=" + ((System.Diagnostics.Stopwatch.GetTimestamp() - dispatched) * scale).ToString("0.0") + "ms");
                }
                if (kind == NetCmd.InspectPerson && result != null)
                {
                    var reply = new NetReader(result.Payload); reply.U16();
                    if (reply.Bool())
                    {
                        var query = new NetReader(m.Payload); query.U16(); query.U8();
                        NetMessage person = NetGameplay.EncodePerson(owner, query.Text());
                        if (person != null) s.SendTo(person);
                    }
                }
                if (kind == NetCmd.GameplayAction || kind == NetCmd.GameplayPlacement)
                    NetGameplay.Send(s, owner, true);
                if (kind == NetCmd.FactionDecision) NetGameplay.Send(s, owner, true);
            };
            s.OnCmdResult += delegate(NetMessage m)
            {
                if (_hosting || !ReferenceEquals(_session, s)) return;
                NetReader r = new NetReader(m.Payload);
                ushort request = r.U16();
                bool ok = r.Bool();
                string detail = r.Text();
                string buildingKey = r.HasMore() ? r.Text() : null;
                PendingOrder pending;
                if (!_pendingOrders.TryGetValue(request, out pending)) return;
                _pendingOrders.Remove(request);
                long dispatched = System.Diagnostics.Stopwatch.GetTimestamp();
                s.OrderTimes.Record((dispatched - pending.StartedAt) * 1000d / System.Diagnostics.Stopwatch.Frequency);
                if (m.ReceivedAt > 0 && m.ReceivedAt >= pending.StartedAt && m.ReceivedAt <= dispatched)
                    s.OrderQueueTimes.Record((dispatched - m.ReceivedAt) * 1000d / System.Diagnostics.Stopwatch.Frequency);
                NetGroups.ResolveLocalMove(pending.Move, ok);
                if (ok && pending.ReplacedMove != null) NetGroups.ResolveLocalMove(pending.ReplacedMove, false);
                if (pending.Kind == NetCmd.FactionDecision) NetGameplay.CommandResult(ok);
                NetPredict.OnResult(request, ok, buildingKey);
                NetNative.OnAdoptResult(request, ok);
                NetHeadquarters.OnResult(request, ok, detail);
                ModPackLog.Info("order " + (ok ? "accepted" : "refused") + " ack=" + s.LastOrderMs.ToString("0.0")
                    + "ms rtt=" + s.RttMs.ToString("0.0") + "ms id=" + request
                    + (m.ReceivedAt == 0 ? "" : " queue=" + ((dispatched - m.ReceivedAt)
                        * 1000d / System.Diagnostics.Stopwatch.Frequency).ToString("0.0") + "ms") + ": " + detail);
                if (!ok)
                {
                    // Gift refusals came back as raw "not enough res_food_rations".
                    string friendly = detail;
                    if (detail.IndexOf("res_food", StringComparison.OrdinalIgnoreCase) >= 0)
                        friendly = "口粮不够，送不了";
                    else if (detail.IndexOf("res_ammo", StringComparison.OrdinalIgnoreCase) >= 0)
                        friendly = "弹药不够，送不了";
                    PushNotice(friendly);
                }
                else if (pending.Confirmation != null)
                    PushNotice("房主已确认：" + (pending.Kind == NetCmd.GameplayAction
                        || pending.Kind == NetCmd.GameplayPlacement ? detail : pending.Confirmation), 8f);
            };
            s.OnPeerLeft += delegate(string reason)
            {
                ModPackLog.Warn("peer left: " + reason);
                // Raised from the socket read loop; hand the cleanup to the main thread.
                Post(delegate { HandlePeerLeft(s, reason); });
            };
        }

        private static void SendInitialState(NetSession s)
        { s.BeginBaseline(InitialStateStream(s)); }

        private static IEnumerable<NetMessage> InitialStateStream(NetSession s)
        {
            NetHost.AttributePlayerSquads();
            // Owner slots must exist before Groups/Wave decoders resolve their bytes.
            var cities = new List<BuildingOp>();
            foreach (BuildingOp city in NetAdopt.CompletedStream())
            { if (city == null) yield return null; else cities.Add(city); }
            yield return NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs());
            NetMessage sight = NetVision.InitialSightFor(NetRoom.OwnerOf(s));
            if (sight != null) yield return sight;
            foreach (NetMessage building in BuildingBaselineStream(cities)) yield return building;
            cities = null;
            foreach (NetMessage state in NetConstructionOrders.BaselineStream()) yield return state;
            foreach (NetMessage state in NetStructureOrders.BaselineStream()) yield return state;
            foreach (NetMessage power in NetPower.BaselineStream(NetRoom.OwnerOf(s))) yield return power;
            SendSlowState(s, true);
            foreach (NetMessage people in NetUnits.BaselineStream()) yield return people;
            foreach (NetMessage group in NetGroups.BaselineStream()) yield return group;
            foreach (NetMessage state in NetVehicleRepairs.BaselineStream()) yield return state;
            foreach (NetMessage state in NetAreaWorks.Baseline()) yield return state;
            foreach (WaveState wave in NetHorde.Collect()) yield return NetCmd.EncWave(wave);
            yield return NetHorde.CollectVirtualGroups();
            foreach (NetMessage wound in NetCombat.BaselineStream()) yield return wound;
            NetEnding.Track(GameBridge.Day, NetObjective.Completed);
            yield return NetEnding.Report();
            string owner = NetRoom.OwnerOf(s);
            if (!string.IsNullOrEmpty(owner)) yield return NetTradeProtocol.Encode(owner);
            NetMessage clock = NetClock.Capture();
            if (clock != null) yield return clock;
            yield return new NetMessage(NetMsg.BaselineReady, new byte[0]);
        }

        private static void SendRevealedGroups(NetSession session, HashSet<string> ids)
        {
            if (!_hosting || session == null || !session.Active || ids == null) return;
            List<GroupState> revealed = NetGroups.CollectSelected(ids);
            List<object> characters = NetUnits.CollectGroupMembers(revealed);
            List<UnitState> definitions = NetUnits.CollectFull(characters);
            for (int i = 0; i < definitions.Count; i += 64)
                session.SendTo(NetCmd.EncUnits(definitions.GetRange(i, Math.Min(64, definitions.Count - i))));
            int batch = Math.Max(1, NetGroups.MaxPerMessage);
            for (int i = 0; i < revealed.Count; i += batch)
                session.SendTo(NetCmd.EncGroups(revealed.GetRange(i, Math.Min(batch, revealed.Count - i))));
            List<CombatState> wounds = NetCombat.CollectFull(characters);
            if (wounds.Count > 0) session.SendTo(NetCmd.EncCombat(wounds));
            NetMessage movement = NetVision.RevealMovement(NetRoom.OwnerOf(session), revealed);
            if (movement != null) session.SendTo(movement);
            foreach (WaveState wave in NetHorde.Collect())
                session.SendTo(NetCmd.EncWave(wave));
        }

        private static void SendRevealedStructures(NetSession session, HashSet<string> keys)
        {
            if (!_hosting || session == null || !session.Active || keys == null || keys.Count == 0) return;
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            List<BuildingOp> buildings = NetAdopt.CompletedForKeys(keys);
            foreach (BuildingOp adopted in buildings) emitted.Add(adopted.Key);
            if (_lastSnapshot != null)
                foreach (WorldBuilding building in _lastSnapshot)
                    if (building != null && keys.Contains(building.Key) && emitted.Add(building.Key))
                        buildings.Add(new BuildingOp { Op = BuildingOp.OpCreate, Key = building.Key,
                            DraftId = building.DraftId, X = building.X, Z = building.Z,
                            Progress = building.Progress, Done = building.Done, Rotation = building.Rotation,
                            ScaleX = building.ScaleX });
            int batch = Math.Max(1, NetSync.MaxOpsPerMessage);
            for (int i = 0; i < buildings.Count; i += batch)
                session.SendTo(NetCmd.EncBuildings(buildings.GetRange(i, Math.Min(batch, buildings.Count - i))));

            string recipient = NetRoom.OwnerOf(session);
            foreach (NetMessage state in NetStructureOrders.Baseline(
                         key => keys.Contains(key) && NetVision.NeedsStructureBaseline(recipient, key),
                         key => NetVision.NoteStructure(recipient, key)))
                session.SendTo(state);
        }

        /// <summary>Main-thread half of a peer drop.</summary>
        /// <summary>连接断了（不是玩家主动走）。</summary>
        private static bool IsDrop(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return false;
            if (reason.IndexOf("room changed", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (reason.IndexOf("room confirmation", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return reason.StartsWith("connection lost", StringComparison.OrdinalIgnoreCase)
                   || reason.StartsWith("could not reach peer", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>结束在线准入和宽限计时，保留原玩家殖民地。</summary>
        private static void RetireSeat(string owner, string why)
        {
            _awaySeats.Remove(owner);
            NetPeerRegistry.Leave(owner);
            // Offline players retain their colony and diplomatic relationships. Only
            // their online admission is released; a newcomer gets a different owner.
            ModPackLog.Info("seat offline, colony retained: " + owner + " (" + why + ")");
        }

        /// <summary>宽限到期的座位逐个清理；到期前回来的人在 OnActivated 里删掉记录。</summary>
        private static void ExpireAwaySeats()
        {
            if (_awaySeats.Count == 0) return;
            List<string> keys = new List<string>(_awaySeats.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                string owner = keys[i];
                if (_awaySeats[owner] > Time.unscaledTime) continue;
                RetireSeat(owner, "grace expired");
                BroadcastRoster();
            }
        }

        private static void HandlePeerLeft(NetSession s, string reason)
        {
            try
            {
                // 旧连接的延迟回调不能关闭后来重连的会话或整个主机房间。
                if (s == null) return;
                if (!_hosting)
                {
                    if (ReferenceEquals(_session, s))
                    {
                        NetLobby.Room cloudflareFallback = null;
                        bool stalledRelay = reason == "could not reach peer: handshake stalled"
                            && s.SelectedTransport == "tcp" && s.SelectedCandidateType == "relay"
                            && NetMenuConfig.IsRelayCode(_s.HostIp);
                        if (stalledRelay || IsDrop(reason) && NetMenuConfig.ValidIp(_s.HostIp))
                        {
                            NetLobby.Room selected = NetMenuConfig.SelectedRoomFor(_s.HostIp, _s.Port);
                            if (selected != null && selected.IsCloudflare
                                && (!stalledRelay || selected.Relay == _s.HostIp && selected.Code != selected.Relay)
                                && NetLobby.ValidCode(selected.Code)
                                && CloudflareSignalingClient.IsValidSignalEndpoint(selected.SignalUrl))
                                cloudflareFallback = selected;
                        }
                        string relayFallback = IsDrop(reason) && s.SteamRemoteId != 0
                            ? (!string.IsNullOrEmpty(s.RoomId) ? _joinRelayCode
                                : !string.IsNullOrEmpty(s.ExpectedRelayCode) ? s.ExpectedRelayCode
                                : NetMenuConfig.RelayFallbackFor(s.SteamRemoteId.ToString())) : "";
                        Leave(reason);
                        if (_reconnectAllowed && cloudflareFallback != null)
                        {
                            _s.HostIp = cloudflareFallback.Code;
                            _s.Port = 7777;
                            NetMenuConfig.RememberRoom(_s.HostIp, _s.Port, cloudflareFallback);
                            _reconnectAt = Time.unscaledTime;
                            if (!_guestScenePending)
                                ModPackHud.SetNetLine((stalledRelay ? "中转握手超时" : "局域网直连不可用")
                                    + "，正在切换到 Cloudflare 房间线路。");
                            ModPackLog.Info("reconnect route switched from " + (stalledRelay ? "relay" : "direct LAN") + " to Cloudflare");
                        }
                        else if (_reconnectAllowed && NetMenuConfig.IsRelayCode(relayFallback))
                        {
                            _joinRelayCode = relayFallback;
                            _retryRelayNext = true;
                            _reconnectAt = Time.unscaledTime;
                            if (!_guestScenePending) ModPackHud.SetNetLine("Steam 连接中断，正在切换到房主的中转线路。");
                            ModPackLog.Info("reconnect route switched from Steam to room relay");
                        }
                        if (!_reconnectAllowed)
                        {
                            string plain = PlainReason(reason);
                            if (!GameStarted()) ShowJoinFailure(plain);
                            else if (_guestRecovery)
                            {
                                PushNotice(plain + "，原联机世界已暂停，请回主菜单。", 15f);
                                if (!DecisionPanel.Active)
                                    DecisionPanel.ShowMessage(plain + "。\n原联机世界已暂停，请返回主菜单后再重新加入。", "联机已断开", "知道了", null);
                            }
                        }
                    }
                    return;
                }
                if (!_hostSessions.Remove(s)) return;
                string owner = NetRoom.OwnerOf(s);
                // Capture the authenticated reservation before Dispose clears MyOwner.
                // Welcome can fail before OnActivated binds the session into NetRoom.
                if (owner == null && s.Role == NetRole.Host && !string.IsNullOrEmpty(s.MyOwner)
                    && NetRoom.SessionOf(s.MyOwner) == null)
                {
                    NetPeer reserved = NetPeerRegistry.Of(s.MyOwner);
                    if (reserved != null && reserved.Active) owner = s.MyOwner;
                }
                s.Dispose();
                if (ReferenceEquals(_session, s))
                {
                    _session = null;
                    for (int i = 0; i < _hostSessions.Count; i++)
                        if (_hostSessions[i].Phase != NetPhase.Dropped
                            && _hostSessions[i].Phase != NetPhase.Idle)
                        { _session = _hostSessions[i]; break; }
                }
                if (owner != null)
                {
                    NetRoom.Remove(owner);
                    NetPeerRegistry.Leave(owner);
                    NetTradeConsent.Disconnect(owner);
                    if (IsDrop(reason))
                    {
                        // 掉线不是退房：席位和基地留着，等他接回来。
                        // 客人侧会自己重试三次（见 _reconnectAllowed），九十秒足够。
                        _awaySeats[owner] = Time.unscaledTime + ReconnectGrace;
                        ModPackLog.Info("seat " + owner + " dropped, holding "
                                        + ReconnectGrace + "s | " + reason);
                    }
                    else
                    {
                        RetireSeat(owner, "left");
                    }
                    BroadcastRoster();
                }
                // 没有客人时仍监听并推进宽限清理，客人才有机会回到原席位。
            }
            catch (Exception e) { ModPackLog.Warn("peer-left handling failed: " + e.Message); }
        }

        /// <summary>
        /// What both sides must agree on before they share a world: the mod build AND the
        /// game build. Two game versions generate different worlds and run different
        /// rules (0.26.10 changed the stockroom, recruiting and farming code), so a mixed
        /// room would desync silently; the handshake now refuses it with both versions named.
        /// </summary>
        private static string ModVersion()
        {
            string game = VersionGuard.GameVersion();
            string build = typeof(ModPackInfo).Assembly.ManifestModule.ModuleVersionId.ToString("N");
            return "IFZ.ModPack " + ModPackInfo.Version + " | build " + build
                   + (string.IsNullOrEmpty(game) ? "" : " | game " + game.Trim());
        }

        /// <summary>Coarse identity of the loaded world: bounds + building count.</summary>
        /// <summary>
        /// Register the host's standing HQ in the two-base registry so the swarm split
        /// and defeat verdict have a starting point. The guest base is added when its
        /// claim order arrives.
        /// </summary>
        private static bool TradePeerReady(string owner)
        {
            if (!_hosting || string.IsNullOrEmpty(owner)) return false;
            NetPeer peer = NetPeerRegistry.Of(owner);
            if (peer == null || !peer.Active) return false;
            if (owner == _mySeat) return true;
            NetSession session = NetRoom.SessionOf(owner);
            return session != null && session.Active && session.WorldSynchronized;
        }

        private static void BindTradeConsent()
        {
            NetTradeConsent.IsReady = TradePeerReady;
            NetTradeConsent.OnChanged = RefreshTradeOffers;
        }

        private static void RefreshTradeOffers()
        {
            if (!_hosting) return;
            NetMenus.SynchronizeTasks(true);
            foreach (string owner in NetRoom.Owners)
            {
                NetSession session = NetRoom.SessionOf(owner);
                if (session != null && session.Active && session.WorldSynchronized)
                    session.SendTo(NetTradeProtocol.Encode(owner));
            }
        }

        private static void SendTradeFeedback(string owner, string text)
        {
            if (!_hosting || string.IsNullOrEmpty(owner)) return;
            if (owner == _mySeat) { PushNotice(text, 12f); return; }
            NetSession session = NetRoom.SessionOf(owner);
            if (session != null && session.Active && session.WorldSynchronized)
                session.SendTo(NetTradeProtocol.Encode(owner, text));
        }

        private static NetTradeConsent.OfferSnapshot DecisionOffer(NetMessage command, string owner)
        {
            if (command == null || NetCmd.KindOf(command.Payload) != NetCmd.TradeDecision) return null;
            try
            {
                var reader = new NetReader(command.Payload); reader.U16(); reader.U8(); string id = reader.Text();
                foreach (var offer in NetTradeConsent.SnapshotFor(owner)) if (offer.Id == id) return offer;
            }
            catch (Exception) { }
            return null;
        }

        private static void NotifyTradeDecision(NetTradeConsent.OfferSnapshot offer, NetMessage command, NetMessage result)
        {
            if (offer == null || result == null) return;
            var ack = new NetReader(result.Payload); ack.U16(); bool ok = ack.Bool(); string reason = ack.Text();
            var reader = new NetReader(command.Payload); reader.U16(); reader.U8(); reader.Text();
            byte choice = reader.U8();
            if (!ok)
            {
                // Failed acceptance consumes the old offer too; the sender must learn why it disappeared.
                if (choice == (byte)NetTradeConsent.Decision.Accept)
                    SendTradeFeedback(offer.Owner, "贸易未能出发：" + reason);
            }
            else if (choice == (byte)NetTradeConsent.Decision.Reject)
                SendTradeFeedback(offer.Owner, NetPeerRegistry.NameOf(offer.Target) + " 拒绝了这次贸易，物资未扣除。");
            else if (choice == (byte)NetTradeConsent.Decision.Cancel)
                SendTradeFeedback(offer.Target, NetPeerRegistry.NameOf(offer.Owner) + " 已撤回贸易提案。");
        }

        internal static bool IsDirectoryInvite(string value)
        { return _lobbyReg != null && value == _lobbyReg.Code; }

        internal static string InviteKind(string value, bool directory)
        {
            if (directory) return "房间号";
            if (NetMenuConfig.IsRelayCode(value)) return "中转码";
            if (NetMenuConfig.IsSteamId(value)) return "Steam ID";
            var routes = NetDiscovery.HostRoutes;
            if (routes != null && !string.IsNullOrEmpty(value))
                foreach (var route in routes)
                    if (route.Name.Length > 0 && value.StartsWith(route.Ip + ":", StringComparison.Ordinal))
                        return UiText.ClipMiddle(route.Name.Replace('<', '＜').Replace('>', '＞'), 14f);
            return "直连地址";
        }

        internal static string CopiedInviteHint(string value, bool isDirectoryCode)
        {
            return (value.Contains(":") ? "直连地址" : InviteKind(value, isDirectoryCode)) + "已复制。请在"
                + (isDirectoryCode ? "「查找房间」搜索：" : "「直接加入」输入：") + value;
        }

        private static bool CopyToClipboard(string text)
        {
            try
            {
                Type t = ReflectionUtil.FindType("UnityEngine.GUIUtility");
                PropertyInfo p = t == null ? null : t.GetProperty("systemCopyBuffer",
                    BindingFlags.Public | BindingFlags.Static);
                if (p == null || !p.CanWrite) return false;
                p.SetValue(null, text, null);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Tell every guest who is seated. Cheap, and only on membership changes.</summary>
        /// <summary>Plain name for a resource id. The panel never shows res_* to a player.</summary>
        private static string ResourceName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "物资";
            string low = id.ToLowerInvariant();
            if (low.IndexOf("food", StringComparison.Ordinal) >= 0) return "口粮";
            if (low.IndexOf("ammo", StringComparison.Ordinal) >= 0) return "弹药";
            if (low.IndexOf("fuel", StringComparison.Ordinal) >= 0) return "燃料";
            if (low.IndexOf("wood", StringComparison.Ordinal) >= 0) return "木材";
            if (low.IndexOf("metal", StringComparison.Ordinal) >= 0) return "金属";
            if (low.IndexOf("med", StringComparison.Ordinal) >= 0) return "药品";
            return "物资";
        }

        private static string DescribeLoot(Dictionary<string, float> loot)
        {
            if (loot == null || loot.Count == 0) return "一些物资";
            string s = "";
            int n = 0;
            foreach (KeyValuePair<string, float> kv in loot)
            {
                if (n > 0) s += "、";
                s += ResourceName(kv.Key) + " ×" + kv.Value.ToString("0");
                if (++n >= 3) break;
            }
            return s;
        }

        /// <summary>
        /// Execute one command against this machine's own world. Used by the host when a
        /// panel button is pressed: the same validation path as a guest order, so a host
        /// cannot do something a guest would be refused.
        /// </summary>
        private static string RunLocal(NetMessage cmd, string owner = null)
        {
            if (_hosting && NativeSaveBlocked()) return "房主正在存档，暂时不能改变世界状态";
            string keep = NetCoop.CurrentOwner;
            NetCoop.Enter(owner ?? _mySeat);
            try
            {
                NetTradeConsent.OfferSnapshot tradeOffer = DecisionOffer(cmd, NetCoop.CurrentOwner);
                NetMessage result = NetCmd.Execute(cmd, BuildEnv(_hosting));
                NotifyTradeDecision(tradeOffer, cmd, result);
                if (result == null) return null;
                NetReader r = new NetReader(result.Payload);
                r.U16();
                bool ok = r.Bool();
                string detail = r.Text();
                if (ok && MayChangeBuildings(NetCmd.KindOf(cmd.Payload))) RequestUrgentBuildingSync();
                // Callers read a non-null string as "the reason it failed". Returning the
                // success token made the host see "convoy sent" instead of the Chinese
                // notice written for exactly that moment.
                return ok ? null : detail;
            }
            catch (Exception e) { return "执行失败：" + e.Message; }
            finally { NetCoop.Enter(keep); }
        }

        private static void BroadcastRoster()
        {
            if (!_hosting) return;
            NetPlayerView.Invalidate();
            NetLobby.UpdatePlayers(NetPeerRegistry.ActiveCount);
            if (NetRoom.Count == 0) return;
            NetRoom.Broadcast(NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs()));
            _rosterBaseRevision = NetBases.Revision;
            _rosterOwnershipRevision = NetCoop.OwnershipRevision;
        }

        private static void ServiceHostBaseRegistration()
        {
            if (!_hosting || NetBases.Of(_mySeat) != null || Time.unscaledTime < _hostBaseRetryAt) return;
            _hostBaseRetryAt = Time.unscaledTime + 2f;
            RegisterHostBase();
        }

        private static bool RegisterHostBase()
        {
            try
            {
                object hq = NetHost.PlayerHq();
                if (hq == null)
                {
                    ModPackLog.VerboseInfo("two-base: host HQ not found yet");
                    return false;
                }
                string id = null;
                float x, z;
                Type st = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                if (st != null)
                {
                    MethodInfo gid = st.GetMethod("GetId", BindingFlags.Public | BindingFlags.Instance);
                    if (gid != null) id = gid.Invoke(hq, null) as string;
                }
                if (!NetPick.PositionOf(hq, out x, out z))
                {
                    ModPackLog.VerboseInfo("two-base: host HQ position unavailable");
                    return false;
                }
                if (string.IsNullOrEmpty(id)) id = "host@" + x.ToString("0") + "," + z.ToString("0");
                NetBases.Base record = NetBases.Register(id, _mySeat, x, z, hq);
                if (record == null)
                {
                    ModPackLog.Warn("two-base: host HQ is already registered to another owner | " + id);
                    return false;
                }
                NetBasesPatches.ReadGeometry(hq, out record.Partial, out record.Horizontal,
                    out record.Length, out record.Rotation);
                ModPackLog.Info("two-base: host base registered " + id);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("two-base: register host failed: " + e.Message);
                return false;
            }
        }

        private static bool _fingerprintWarned;

        /// <summary>Map bounds alone cannot identify a city or supply a loadable guest offer.</summary>
        private static int MapFingerprint()
        {
            try
            {
                int x, y, z;
                if (!ReadCityCoordinate(out x, out y, out z) || z <= 0 || x == 0 && y == 0)
                {
                    WarnFingerprint("city coordinate unavailable");
                    return 0;
                }
                Type initializer = ReflectionUtil.FindType("ZenjectExtensions.Installers.GameInitializer");
                PropertyInfo padding = initializer == null ? null : initializer.GetProperty("Padding");
                PropertyInfo expedition = initializer == null ? null : initializer.GetProperty("ExpeditionSize");
                if (padding == null || expedition == null) return 0;
                int p = Convert.ToInt32(padding.GetValue(null, null));
                int e = Convert.ToInt32(expedition.GetValue(null, null));
                int fp = unchecked(((x * 73856093 ^ y * 19349663 ^ z * 83492791) * 31 + p) * 31 + e);
                return fp == 0 ? 1 : fp;
            }
            catch (Exception e)
            {
                WarnFingerprint(e.Message);
                return 0;
            }
        }

        private static void WarnFingerprint(string why)
        {
            if (_fingerprintWarned) return;
            _fingerprintWarned = true;
            ModPackLog.Warn("city fingerprint unavailable: " + why
                            + " - a queued online session cannot start");
        }

        // ------------------------------------------------- host broadcast

        private static void BroadcastClock()
        {
            if (NetRoom.Count == 0) return;
            NetMessage clock = NetClock.PollHost(System.Diagnostics.Stopwatch.GetTimestamp());
            if (clock == null) return;
            foreach (var peer in NetRoom.Snapshot)
                if (peer.Session.Active && peer.Session.WorldSynchronized) peer.Session.SendTo(clock);
        }

        private static void HostBroadcast(float dt)
        {
            BroadcastClock();
            NetPerf.Begin();
            try
            {
                NetStructureOrders.Tick(dt, NetRoom.Broadcast);
            }
            catch (Exception e) { NoteTickStage("指令", e); }
            finally { NetPerf.End("指令"); }
            NetPerf.Begin();
            try
            {
                NetHost.AttributePlayerSquads();
            }
            catch (Exception e) { NoteTickStage("归属", e); }
            finally { NetPerf.End("归属"); }
            // Native events can create waves without SpawnSwarm. Bounded resync also
            // repairs pre-load packets and announces retired waves to every guest.
            if (NetCadence.Due(ref _hordeClock, dt, .5f))
            {
                NetPerf.Begin();
                try
                {
                    foreach (WaveState wave in NetHorde.Collect(true))
                        NetRoom.Broadcast(NetCmd.EncWave(wave));
                    NetRoom.Broadcast(NetHorde.CollectVirtualGroups());
                }
                catch (Exception e) { NoteTickStage("波次", e); }
                finally { NetPerf.End("波次"); }
            }
            // squads: check every frame, send at most ~30 times a second. Collect() keeps
            // a baseline and returns only squads that actually changed, so a standing
            // guard costs nothing and a new destination leaves in the next frame instead
            // of waiting out a slow polling window.
            // A long frame only has one current world to send. Preserve the
            // fractional interval without replaying missed polls on later frames.
            _groupClock += dt;
            if (_groupClock >= 1f / 30f)
            {
                _groupClock %= 1f / 30f;
                NetPerf.Begin();
                try
                {
                    List<GroupState> squads = NetGroups.Collect();
                    if (squads.Count > 0)
                    {
                        NetMessage update = NetCmd.EncGroups(squads);
                        update.PreferFast = !NetGroups.LastCollectedNeedsReliable;
                        NetRoom.Broadcast(update);
                    }
                }
                catch (Exception e) { NoteTickStage("群组", e); }
                finally { NetPerf.End("群组"); }
            }
            // people: 10 Hz ring sample, so the guest's world follows ours
            _unitClock += dt;
            if (_unitClock >= NetDelta.SendInterval)
            {
                _unitClock %= NetDelta.SendInterval;
                NetPerf.Begin();
                try
                {
                    List<UnitState> people = NetUnits.Collect();
                    if (people.Count > 0)
                    {
                        NetMessage update = NetCmd.EncUnits(people);
                        update.PreferFast = !NetUnits.LastCollectedNeedsReliable;
                        NetRoom.Broadcast(update);
                    }
                }
                catch (Exception e) { NoteTickStage("人员", e); }
                finally { NetPerf.End("人员"); }
            }
            // wounds: check every frame, send at most 20 times a second. NetCombat keeps
            // a per-person baseline and rotates through the roster, so a hit is caught in
            // the frame it lands while a calm room stays silent.
            _combatClock += dt;
            if (_combatClock >= 0.05f)
            {
                _combatClock %= 0.05f;
                NetPerf.Begin();
                try
                {
                    List<CombatState> wounds = NetCombat.Collect();
                    if (wounds.Count > 0) NetRoom.Broadcast(NetCmd.EncCombat(wounds));
                }
                catch (Exception e) { NoteTickStage("伤势", e); }
                finally { NetPerf.End("伤势"); }
            }
            // The raw movement stream predates native unit/group mirrors and
            // no production renderer consumes it. Keep receiving Delta frames
            // for old hosts, but do not spend a second sampling, serialising
            // and queue slot on every guest for data that is already sent by
            // NetUnits/NetGroups.
            // slow heartbeat: sample ten times a second, but put it on the wire only
            // when the purse / clock / pact / order actually moved. A full copy every
            // five seconds heals any drift so a long room never goes stale.
            _slowClock += dt;
            if (_slowClock >= 0.1f)
            {
                _slowClock %= 0.1f;
                NetPerf.Begin();
                try
                {
                    List<NetRoom.Entry> peers = NetRoom.Snapshot;
                    if (peers.Count > 0)
                    {
                        SharedSlowFields shared = CaptureSharedSlowFields();
                        for (int i = 0; i < peers.Count; i++) SendSlowStateWithShared(peers[i].Session, false, shared);
                    }
                }
                catch (Exception e) { NoteTickStage("慢状态", e); }
                finally { NetPerf.End("慢状态"); }
            }
        }

        private sealed class SharedSlowFields
        {
            public string WarLine;
            public int Day, Hour;
            public float Speed;
        }

        private static SharedSlowFields CaptureSharedSlowFields()
        {
            return new SharedSlowFields
            {
                WarLine = NetWar.ScoreLine(),
                Day = NetClock.LocalDay(),
                Hour = NetClock.LocalHour(),
                Speed = NetClock.LocalSpeed()
            };
        }

        private static void SendSlowState(NetSession session, bool force)
        {
            SendSlowStateWithShared(session, force, null);
        }

        private static void SendSlowStateWithShared(NetSession session, bool force, SharedSlowFields shared)
        {
            string owner = NetRoom.OwnerOf(session);
            if (string.IsNullOrEmpty(owner) || session == null || !session.Active || session.AwaitingGuestCity) return;
            NetGameplay.Send(session, owner, force);
            string keep = NetCoop.CurrentOwner;
            NetCmd.SlowState state;
            NetCoop.Enter(owner);
            try { state = BuildSlowStateWithShared(shared ?? CaptureSharedSlowFields()); }
            finally { NetCoop.Enter(keep); }
            NetCmd.SlowState previous;
            _lastSlowByOwner.TryGetValue(owner, out previous);
            float last;
            bool full = !_lastSlowFullByOwner.TryGetValue(owner, out last)
                        || Time.unscaledTime - last >= 5f || Time.unscaledTime < last;
            if (!force && !full && !NetCmd.SlowStateChanged(state, previous)) return;
            session.SendTo(NetCmd.EncSlowState(state));
            _lastSlowByOwner[owner] = state;
            if (force || full) _lastSlowFullByOwner[owner] = Time.unscaledTime;
        }

        private static NetCmd.SlowState BuildSlowState()
        {
            return BuildSlowStateWithShared(CaptureSharedSlowFields());
        }

        private static int LegacyBalance(Dictionary<string, float> stock, string id)
        {
            float amount;
            if (!stock.TryGetValue(id, out amount)) return 0;
            return amount >= int.MaxValue ? int.MaxValue : (int)amount;
        }

        private static NetCmd.SlowState BuildSlowStateWithShared(SharedSlowFields shared)
        {
            float hx = 0f, hz = 0f;
            NetBases.Base home = NetBases.Of(NetCoop.CurrentOwner);
            if (home != null && home.Alive) { hx = home.X; hz = home.Z; }
            else if (NetCoop.CurrentOwner == NetBases.HostSeat)
            {
                object hq = NetHost.PlayerHq();
                if (hq != null) HqPosition(hq, out hx, out hz);
            }
            // B's purse, not A's stockroom: the guest draws its own numbers on screen
            // and its own copy of the treasury is not the one being spent.
            var stock = NetTreasury.SnapshotResourcesForNetwork();
            return new NetCmd.SlowState
            {
                HqX = hx,
                HqZ = hz,
                Tide = NetPact.Tide,
                Truce = NetPact.AtPeace,
                Food = LegacyBalance(stock, "res_food_rations"),
                Ammo = LegacyBalance(stock, "res_ammo"),
                Wood = LegacyBalance(stock, "res_wood"),
                Fuel = LegacyBalance(stock, "res_fuel"),
                Drugs = LegacyBalance(stock, "res_drugs"),
                Resources = stock,
                TradeLine = LocalTradeStatus(NetCoop.CurrentOwner),
                WarLine = shared.WarLine,
                SiegeLine = NetWar.SiegeLine(NetCoop.CurrentOwner),
                Day = shared.Day,
                Hour = shared.Hour,
                Speed = shared.Speed,
                ObjId = NetObjective.Current == null ? 0 : NetObjective.Current.Id,
                ObjResource = NetObjective.Current == null ? "" : NetObjective.Current.Resource,
                ObjGoal = NetObjective.Current == null ? 0f : NetObjective.Current.Goal,
                ObjPool = NetObjective.Current == null ? 0f : NetObjective.Current.Pool,
                ObjStart = NetObjective.Current == null ? 0 : NetObjective.Current.StartHour,
                ObjEnd = NetObjective.Current == null ? 0 : NetObjective.Current.EndHour,
                ObjDone = NetObjective.Current != null && NetObjective.Current.Done ? 1 : 0
            };
        }

        private static void HqPosition(object hq, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                PropertyInfo pos = GameBridge.Prop(hq.GetType(), "Position");
                object v = pos == null ? null : pos.GetValue(hq, null);
                if (v == null) return;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
            }
            catch (Exception) { }
        }

        // --------------------------------------------- client slow state

        private static float _hqX, _hqZ;
        private static bool _hasHq;
        private static int _food, _ammo, _wood;
        private static bool _purseSeen;
        private static string _guestStockOwner;
        private static Dictionary<string, float> _guestStock;
        private static string _remoteTradeLine, _remoteWarLine, _remoteSiegeLine;

        private static string LocalTradeStatus(string owner)
        {
            int active = 0, related = 0;
            var visible = new List<NetTrade.Convoy>();
            IReadOnlyList<NetTrade.Convoy> all = NetTrade.All;
            for (int i = all.Count - 1; i >= 0; i--)
            {
                NetTrade.Convoy convoy = all[i];
                if (convoy == null || convoy.State != 0) continue;
                active++;
                bool mine = !string.IsNullOrEmpty(owner)
                    && (convoy.Owner == owner || convoy.Target == owner);
                if (!mine) continue;
                related++;
                if (visible.Count < 4) visible.Add(convoy);
            }
            string text = active == 0 ? "在途 0 支：当前没有在途车队。"
                : "在途 " + active + " 支"
                    + (!string.IsNullOrEmpty(owner) && related != active ? "（你相关 " + related + " 支）" : "") + "。";
            text += "全房累计：送达 " + NetTrade.Delivered + " · 被劫 " + NetTrade.Raided
                + " · 丢失 " + NetTrade.Lost + "。";
            for (int i = 0; i < visible.Count; i++)
            {
                NetTrade.Convoy convoy = visible[i];
                string route = convoy.Leg == 0
                    ? "运往 " + NetPeerRegistry.NameOf(convoy.Target)
                    : "返回 " + NetPeerRegistry.NameOf(convoy.Owner);
                string cargo = TradeCargo(convoy.Cargo);
                string state;
                if (convoy.BesiegedAt >= 0f)
                    state = "正在被围，救援窗口还剩 "
                        + Math.Max(0, (int)Math.Ceiling(NetTrade.RescueWindow
                            - Math.Max(0f, GameBridge.Now - convoy.BesiegedAt))) + " 秒";
                else
                {
                    float dx = convoy.AtX - convoy.ToX, dz = convoy.AtZ - convoy.ToZ;
                    float distance = (float)Math.Sqrt(dx * dx + dz * dz);
                    state = distance <= NetTrade.ArriveRadius ? "即将抵达"
                        : distance <= 150f ? "接近目标" : "正在赶路";
                }
                text += "\n· " + route + "：" + cargo + " · " + state
                    + (i == 0 ? " · 点“召回车队”会先撤这支" : "");
            }
            if (related > visible.Count)
                text += "\n· 另有 " + (related - visible.Count) + " 支在途，可在事件记录查看。";
            return text;
        }

        private static string TradeCargo(Dictionary<string, float> cargo)
        {
            if (cargo == null || cargo.Count == 0) return "空车";
            string first = "";
            int count = 0;
            foreach (KeyValuePair<string, float> item in cargo)
            {
                if (item.Value <= 0f) continue;
                count++;
                if (first.Length == 0)
                    first = NetTreasury.Word(item.Key) + " " + item.Value.ToString("0.##",
                        System.Globalization.CultureInfo.InvariantCulture);
            }
            if (count == 0) return "空车";
            return count > 1 ? first + "等 " + count + " 种" : first;
        }

        public static int FoodShown { get { return _food; } }
        public static int AmmoShown { get { return _ammo; } }
        public static int WoodShown { get { return _wood; } }

        private static void ApplySlowState(NetMessage m)
        {
            NetCmd.SlowState s = NetCmd.DecSlowState(m.Payload);
            _hqX = s.HqX;
            _hqZ = s.HqZ;
            NetBases.Base home = NetBases.Of(_mySeat);
            _hasHq = home != null && home.Alive;
            NetPact.RestoreTide(s.Tide);
            if (s.Truce != NetPact.Truce) NetPact.SetPact(s.Truce, null);
            // A partial snapshot omits unreadable entries. Legacy peers send only the integers.
            _guestStockOwner = _mySeat;
            _guestStock = s.Resources ?? new Dictionary<string, float>(StringComparer.Ordinal)
            {
                { "res_food_rations", s.Food }, { "res_ammo", s.Ammo }, { "res_wood", s.Wood },
                { "res_fuel", s.Fuel }, { "res_drugs", s.Drugs }
            };
            if (s.Resources == null || s.Resources.ContainsKey("res_food_rations")) _food = s.Food;
            if (s.Resources == null || s.Resources.ContainsKey("res_ammo")) _ammo = s.Ammo;
            if (s.Resources == null || s.Resources.ContainsKey("res_wood")) _wood = s.Wood;
            if (s.Resources == null || s.Resources.Count != 0) _purseSeen = true;
            _remoteTradeLine = s.TradeLine; _remoteWarLine = s.WarLine; _remoteSiegeLine = s.SiegeLine;
            // the game's own resource panel reads this machine's container, so put B's
            // real numbers there - otherwise it shows a stock nobody spends
            if (s.Resources != null) NetMirror.MirrorResources(s.Resources);
            else NetMirror.Mirror(s.Food, s.Ammo, s.Wood, s.Fuel, s.Drugs);
            NetClock.Follow(s.Day, s.Hour, s.Speed);
            // A guest cannot run the order clock (only the host owns it), but it must see
            // the same order and be able to contribute into it.
            if (!_hosting)
                NetObjective.ApplyRemote(s.ObjId, s.ObjResource, s.ObjGoal, s.ObjPool,
                                         s.ObjStart, s.ObjEnd, s.ObjDone != 0);
        }

        // ------------------------------------------------- host exec env

        private static NetCmd.Env BuildEnv(bool hostAuthority = false)
        {
            return new NetCmd.Env
            {
                HostAuthority = hostAuthority,
                CanInspectPerson = delegate(string id) { return NetGameplay.EncodePerson(NetCoop.CurrentOwner, id) != null; },
                GameplayAction = delegate(byte action, object target)
                {
                    return action == 2 ? GameplayPresentation.ExecuteRepair(NetCoop.CurrentOwner)
                        : GameplayPresentation.ExecuteSquad(NetCoop.CurrentOwner, target, action);
                },
                GameplayPlacement = delegate(byte action, object target, Vector3 position)
                {
                    if (!WorldAuthority) return "只有房主能执行地图放置命令。";
                    if (action == 2)
                        return GameplayPresentation.CancelSquadPlacement(NetCoop.CurrentOwner, target);
                    if (action > 1) return "未知的地图放置命令。";
                    Vector3 ground;
                    if (!GameplayPlacementMap.TrySampleGroundForPlacement(position, out ground))
                        return "无法读取地图地形高度，放置未执行。";
                    return GameplayPresentation.ExecuteSquadPlacement(NetCoop.CurrentOwner, target, action,
                        ground);
                },
                ResolveGroup = delegate(int handle) { return NetHost.GroupByHandle(handle); },
                GroundMove = NetWorld.MoveGround,
                ResolvePlayerHq = delegate { return NetHost.PlayerHq(); },
                ResolveStructureNear = null,      // raids only this phase; strikes stay real later
                OrderTarget = delegate(object group, object target, bool temp, bool intr)
                {
                    NetHost.OrderTarget(group, target, temp, intr);
                },
                ClearTarget = delegate(object group) { NetHost.ClearTarget(group); },
                SetTide = delegate(float mult) { NetPact.SetTide(mult); },
                SetPact = delegate(bool truce) { NetPact.SetPact(truce, new PactEnv
                {
                    Apply = delegate(bool t) { NetHost.ApplyPact(t); }
                }); },
                OrderMoveGroup = delegate(object group, float mx, float mz)
                {
                    NetWorld.MoveGroup(group, mx, mz);
                },
                Coop = CoopEnv(),
                SetTimeSpeed = NetClock.ApplyRequest,
                SquadIntent = NetOrders.ExecuteIntent,
                LootDiscard = NetLoot.ExecuteDiscard,
                ClaimBase = delegate(float cx, float cz, string owner, float partial)
                {
                    return NetBasesPatches.ClaimAt(cx, cz, owner, partial);
                },
                ClaimSelected = NetBasesPatches.ClaimSelected,
                ClaimGeometry = NetBasesPatches.ClaimSelectedGeometry,
                Recruit = delegate(float rx, float rz, string owner, int weapon, int gear, int[] skills)
                {
                    return NetRecruit.RecruitAt(rx, rz, owner, weapon, gear, skills);
                },
                RecruitEx = delegate(float rx, float rz, string owner, int weapon, int gear,
                                     int[] skills, int training)
                {
                    return NetRecruit.RecruitAt(rx, rz, owner, weapon, gear, skills, training);
                },
                GetTruce = delegate { return NetPact.Truce; }
            };
        }

        /// <summary>Show a line for a few seconds - a refused order must not vanish.</summary>
        /// <summary>
        /// 全房每人一份里程碑补给。走的是全房任务同一条原生奖励发放路径，
        /// 不另养一套经济代码——多一套就多一处会算错的地方。
        /// </summary>
        private static void PayMilestone(string[] pairs)
        {
            NetMilestone.Pay(pairs);
        }

        /// <summary>Refuse an action and tell the button, so it cannot flash success.</summary>
        private static void Refuse(string text, float seconds = 6f)
        {
            NetMenus.ActionFailed = true;
            PushNotice(text, seconds);
        }

        public static void PushNotice(string text)
        {
            PushNotice(text, 6f);
        }

        /// <summary>Same, but held for a caller-chosen time (city loads take minutes).</summary>
        public static void PushNotice(string text, float seconds)
        {
            if (string.IsNullOrEmpty(text)) return;
            PushStatus(text, seconds);
            int generation = _roomGeneration;
            int revision = _noticeRevision;
            float until = _noticeUntil;
            // Progress belongs in the native loading screen / room status. A modal
            // cannot survive native ClearReferences during a scene transition.
            if (seconds >= 12f && _guestCityLoad == null && !SceneSwitching()
                && !NetMenus.PanelOpen && !DecisionPanel.Active
                && (!GameStarted() || !NativePanelInject.Injected))
                DecisionPanel.ShowMessage(text, "联机提示", "知道了", null, null, null,
                    delegate { return generation == _roomGeneration && revision == _noticeRevision
                        && Time.unscaledTime <= until; });
        }

        private static void PushStatus(string text, float seconds)
        {
            NetMenus.ShowRoomFeedback(text, seconds);
            NetMenus.ReceiveMessage("联机提示", text, "notice", "");
            NativeMessageEntry.ShowNotice("联机提示", text);
            _notice = text;
            _noticeUntil = Time.unscaledTime + Mathf.Max(1f, seconds);
            unchecked { _noticeRevision++; }
        }

        /// <summary>Current on-screen notice (empty when nothing to say).</summary>
        public static string NoticeLine()
        {
            if (_notice.Length == 0) return "";
            if (Time.unscaledTime > _noticeUntil) { _notice = ""; return ""; }
            return "! " + _notice;
        }

        // ------------------------------------------------------- world sync

        /// <summary>
        /// Host side: diff the placeables and ship their changes. Idle scans run
        /// twice a second; an accepted building command can bring the next scan forward to
        /// 0.1s. The first pass seeds change tracking; each joining peer receives
        /// the complete current state through SendBuildingBaseline.
        /// </summary>
        private static void SyncBuildings(float dt)
        {
            if (!_hosting || !NetSync.Bound) return;
            if (!NetCadence.Due(ref _syncClock, dt, _syncUrgent ? .1f : .5f)) return;
            if (_syncUrgent) _syncClock = 0f;
            _syncUrgent = false;
            List<WorldBuilding> now = NetSync.Scan();
            if (!_syncSeeded)
            {
                _baseSnapshot = now;
                _lastSnapshot = now;
                _syncSeeded = true;
                ModPackLog.Info("world sync: baseline " + now.Count + " structures");
                return;
            }
            List<BuildingOp> dropped;
            List<BuildingOp> ops = NetSync.Diff(_lastSnapshot, now, out dropped, true);
            _lastSnapshot = now;

            // Anything the cap pushed out is still owed to the peers. Send it first next
            // time; otherwise a busy frame silently desynced every guest forever.
            var send = new List<BuildingOp>();
            if (_carriedOps.Count > 0) { send.AddRange(_carriedOps); _carriedOps.Clear(); }
            send.AddRange(ops);
            if (dropped != null) send.AddRange(dropped);
            send.AddRange(NetAdopt.CompletedChanges());
            send = MergeBuildingUpdates(send);
            if (send.Count > NetSync.MaxOpsPerMessage)
            {
                _carriedOps.AddRange(send.GetRange(NetSync.MaxOpsPerMessage,
                                                   send.Count - NetSync.MaxOpsPerMessage));
                send.RemoveRange(NetSync.MaxOpsPerMessage,
                                 send.Count - NetSync.MaxOpsPerMessage);
            }
            if (send.Count == 0) return;
            NetRoom.Broadcast(NetCmd.EncBuildings(send));
        }

        private static bool CommandAccepted(NetMessage result)
        {
            if (result == null || result.Payload == null || result.Payload.Length < 3) return false;
            try
            {
                NetReader reader = new NetReader(result.Payload);
                reader.U16();
                return reader.Bool();
            }
            catch (Exception) { return false; }
        }

        private static bool MayChangeBuildings(byte kind)
        {
            return kind == NetCmd.Build || kind == NetCmd.Adopt || kind == NetCmd.PartialAdapt
                || kind == NetCmd.ClaimBase || kind == NetCmd.StructureIntent || kind == NetCmd.ConstructionIntent
                || kind == NetCmd.WorkIntent || kind == NetCmd.AreaWorkIntent || kind == NetCmd.PowerIntent
                || kind == NetCmd.GameplayAction;
        }

        private static void RequestUrgentBuildingSync()
        {
            if (_hosting && _syncSeeded) _syncUrgent = true;
        }

        private static List<BuildingOp> MergeBuildingUpdates(List<BuildingOp> updates)
        {
            // Keep one owed state per building. Dropping a queue tail loses creates
            // forever; retaining every progress tick instead grows with elapsed time.
            var merged = new List<BuildingOp>();
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < updates.Count; i++)
            {
                BuildingOp next = updates[i];
                int at;
                if (!positions.TryGetValue(next.Key, out at))
                {
                    positions.Add(next.Key, merged.Count);
                    merged.Add(next);
                    continue;
                }
                merged[at] = MergeBuildingUpdate(merged[at], next);
            }
            return merged;
        }

        private static BuildingOp MergeBuildingUpdate(BuildingOp previous, BuildingOp next)
        {
            if (previous.Op == BuildingOp.OpCreate
                && (next.Op == BuildingOp.OpProgress || next.Op == BuildingOp.OpComplete))
            {
                if (next.Op == BuildingOp.OpComplete)
                { previous.Done = true; previous.Progress = 1f; }
                else if (!previous.Done) previous.Progress = next.Progress;
                return previous;
            }
            return previous.Op == BuildingOp.OpComplete && next.Op == BuildingOp.OpProgress ? previous : next;
        }

        /// <summary>
        /// Guests load the host's city, not its native save. Send every current
        /// placeable, including structures built before the room was opened.
        /// </summary>
        private static void SendBuildingBaseline(NetSession s)
        { foreach (NetMessage message in BuildingBaselineStream()) if (message != null) s.SendTo(message); }

        private static IEnumerable<NetMessage> BuildingBaselineStream(List<BuildingOp> capturedCities = null)
        {
            int cap = Math.Min(ushort.MaxValue, Math.Max(1, NetSync.MaxOpsPerMessage));
            if (capturedCities != null)
            {
                for (int i = 0; i < capturedCities.Count; i += cap)
                    yield return NetCmd.EncBuildings(capturedCities.GetRange(i, Math.Min(cap, capturedCities.Count-i)));
            }
            else
            {
                var cityBatch = new List<BuildingOp>();
                foreach (BuildingOp city in NetAdopt.CompletedStream())
                {
                    if (city == null) { yield return null; continue; }
                    cityBatch.Add(city);
                    if (cityBatch.Count == cap) { yield return NetCmd.EncBuildings(cityBatch); cityBatch.Clear(); }
                }
                if (cityBatch.Count > 0) yield return NetCmd.EncBuildings(cityBatch);
            }
            var creates = new List<BuildingOp>(); int count = 0;
            foreach (WorldBuilding building in NetSync.ScanStream())
            {
                if (building == null) { yield return null; continue; }
                count++;
                creates.Add(new BuildingOp
                {
                    Op = BuildingOp.OpCreate, Key = building.Key, DraftId = building.DraftId,
                    X = building.X, Z = building.Z, Progress = building.Progress, Done = building.Done,
                    Rotation = building.Rotation, ScaleX = building.ScaleX
                });
                if (creates.Count == NetSync.MaxOpsPerMessage)
                { yield return NetCmd.EncBuildings(creates); creates.Clear(); }
            }
            if (creates.Count > 0) yield return NetCmd.EncBuildings(creates);
            ModPackLog.Info("world sync: sent " + count + " structures to the newcomer");
        }

        /// <summary>Client side: materialise the host's structures in our own world.</summary>
        private static void ApplyBuildings(NetMessage msg)
        {
            foreach (BuildingOp op in NetCmd.DecBuildings(msg.Payload))
            {
                if (op.Op == BuildingOp.OpRemove)
                {
                    CancelBuildingRetry(op.Key);
                    NetStructureOrders.StructureRemoved(op.Key);
                    int handle = NetBuild.KeyedHandle(op.Key);
                    if (handle != 0) NetBuild.DropReplica(handle);
                    NetBuild.Unkey(op.Key);
                    continue;
                }
                if (op.Op == BuildingOp.OpCreate || op.Op == BuildingOp.OpAdopted)
                    NetStructureOrders.StructureCreated(op.Key);
                PendingBuilding pending;
                if (_pendingBuildings.TryGetValue(op.Key, out pending))
                {
                    pending.Update = MergeBuildingUpdate(pending.Update, op);
                    continue;
                }
                if (!TryApplyBuilding(op) && !_hosting && _session != null && _session.Active)
                    _pendingBuildings.Add(op.Key, new PendingBuilding { Update = op });
            }
        }

        private static bool TryApplyBuilding(BuildingOp op)
        {
            if (!ApplyNativeBuilding(op)) return false;
            NetPower.StructureReady(op.Key);
            return true;
        }

        private static bool ApplyNativeBuilding(BuildingOp op)
        {
            if (op.Op == BuildingOp.OpAdopted)
                return NetAdopt.ApplyAdopted(op.Key, op.DraftId, op.Partial, op.Horizontal, op.Length, op.Rotation);
            int handle = NetBuild.LiveReplica(op.Key);
            switch (op.Op)
            {
                case BuildingOp.OpCreate:
                    if (handle == 0 && !_hosting && NetPredict.Adopt(op)) handle = NetBuild.LiveReplica(op.Key);
                    if (handle == 0) handle = NetBuild.SpawnReplica(op.DraftId, op.X, op.Z, op.Rotation, op.ScaleX);
                    if (handle == 0) return false;
                    NetBuild.MapKey(op.Key, handle);
                    if (!NetBuild.ApplyReplicaGeometry(handle, op.Rotation, op.ScaleX)) return false;
                    return op.Done ? NetBuild.FinishReplica(handle)
                        : op.Progress == 0f || NetBuild.SetReplicaProgress(handle, op.Progress);
                case BuildingOp.OpProgress:
                    return handle != 0 && NetBuild.SetReplicaProgress(handle, op.Progress);
                case BuildingOp.OpComplete:
                    return handle != 0 && NetBuild.FinishReplica(handle);
                default:
                    throw new InvalidOperationException("unknown building operation");
            }
        }

        internal static void CancelBuildingRetry(string key)
        { _pendingBuildings.Remove(key); }

        private static bool RetryBuildings(float dt)
        {
            if (_pendingBuildings.Count == 0) return true;
            _buildingRetryClock += dt;
            if (_buildingRetryClock < .25f) return false;
            _buildingRetryClock = 0f;
            foreach (PendingBuilding pending in NetSync.PendingBatch(_pendingBuildings, 12, ref _buildingCursor))
            {
                BuildingOp op = pending.Update;
                if (TryApplyBuilding(op)) _pendingBuildings.Remove(op.Key);
                else if (++pending.Retries >= 40)
                    throw new InvalidOperationException("building could not be restored: " + op.Key
                        + (op.Op == BuildingOp.OpAdopted ? " " + NetAdopt.LastApplyError : ""));
            }
            return _pendingBuildings.Count == 0;
        }

        private static void ResetBuildingRetries()
        {
            _pendingBuildings.Clear();
            _buildingCursor = 0;
            _buildingRetryClock = 0f;
        }

        // ---------------------------------------------------------- view

        private static void RefreshHud()
        {
            // One line a player can read at a glance: who I am, who I am with, how the
            // link is, and how the bases stand. Diagnostics live on Alt+J; a real problem
            // (order refused, link dropped, a layer dead) gets its own line below.
            string line = NetView.HudLine(SessionActive, PeerName,
                _session == null ? -1f : _session.RttMs, NetPact.AtPeace,
                _hosting, NetBases.Count > 0 ? NetBases.Line() : "",
                _session == null ? "tcp" : _session.SelectedTransport,
                _session == null ? "direct" : _session.SelectedCandidateType);
            int unread = NetMenus.UnreadCount();
            if (unread > 0) line += " · 未读 " + unread;

            // Line two: only what needs attention right now.
            string alert = NoticeLine();
            string selfCheck = NetDiag.Verdict(_hosting);
            if (selfCheck.Length > 0)
                alert = alert.Length > 0 ? alert + "　" + selfCheck : selfCheck;
            // 大厅保活断了 = 朋友搜不到这个房间。以前只有日志知道，房主只能等投诉。
            string heartbeat = NetLobby.HeartbeatProblem;
            if (heartbeat.Length > 0)
                alert = alert.Length > 0 ? alert + "　" + heartbeat : heartbeat;

            // 状态只写一处：ModPackHud 的缓存。官方时钟 Tooltip 由
            // NativePanelInject 从同一份缓存读取，不再有两份会走散的文本。
            string text = alert.Length > 0 ? line + "\n" + alert : line;
            if (text == _lastHudText) return;
            _lastHudText = text;
            NativePanelInject.SetLine(text);
        }

        private static string GuestPurseLine()
        {
            if (!_purseSeen) return "库房 等待房主";
            return "库房 " + NetTreasury.Word("res_food_rations") + " " + _food
                   + " · " + NetTreasury.Word("res_ammo") + " " + _ammo
                   + " · " + NetTreasury.Word("res_wood") + " " + _wood;
        }

        private static bool GameStarted()
        {
            try { return ModPackRunner.GameStarted(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// <summary>
    /// 自检 / 结算信息板。2026-11-29 起不再自建 uGUI 画布：
    /// 整页内容交给游戏自己的 DecisionPopup，文字 + 一个「知道了」按钮。
    /// </summary>
    public static class BoardPanel
    {
        public static string LastFallback { get; private set; } = "";

        /// <summary>显示原生信息页；确认或失去窗口都应释放入口状态。</summary>
        public static bool Show(string content, string title = "联机信息", Action onClose = null,
                                Action onDisplayFailure = null, Func<bool> isCurrent = null)
        {
            LastFallback = "";
            if (string.IsNullOrEmpty(content)) return false;
            Action failed = delegate
            {
                PreserveReport(content);
                if (onDisplayFailure != null) onDisplayFailure();
            };
            if (DecisionPanel.ShowMessage(content, title, "知道了", onClose, onClose,
                failed, isCurrent)) return true;
            failed();
            return false;
        }

        private static void PreserveReport(string content)
        {
            LastFallback = content;
            ModPackHud.SetNetLine("官方弹窗不可用，详细联机信息已写入日志");
            ModPackLog.Warn("board popup unavailable; information follows:\n" + content);
        }

        /// <summary>官方弹窗由玩家通过其原生按钮关闭，不再拥有可隐藏的自建面板。</summary>
    }
}
