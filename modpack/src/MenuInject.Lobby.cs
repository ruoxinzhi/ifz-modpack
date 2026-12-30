using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace IFZ.ModPack
{
    public static partial class MenuInject
    {
        private enum TitleTab { Browse, Direct, Host }
        private const int RoomsPerPage = 4;
        private const int DefaultTitlePort = 7777;
        private const float TitleSearchFreshSeconds = 30f;
        private const float LobbyWidth = 920f, LobbyHeight = 660f, ContentWidth = 828f;
        private static readonly List<NetLobby.Room> _lobbyRooms = new List<NetLobby.Room>();
        private static NetMenuConfig.Draft _draft = new NetMenuConfig.Draft();
        private static TitleTab _selectedTitleTab;
        private static object _root, _titlePanel, _titleGroup, _ipField, _portField, _roomField, _roomCodeText, _playerNameField;
        private static object _status, _searchStatus, _searchField, _searchButton, _roomPageText, _previousRooms, _nextRooms;
        private static object[] _sections;
        private static object[] _titleTabButtons;
        private static float _titleTextScale = 1f;
        private static TitleRoomRow[] _roomRows;
        private static object _lanPanel, _lanState, _lanName, _lanDetails, _lanCount, _lanJoin, _lanJoinText, _previousLan, _nextLan, _lanRoute, _lanRouteText;
        private static object _portRow, _portLabel, _portError, _hostAdvancedText, _titleErrorFocus;
        private static object _publicHost, _lanHost, _hostNetworkStatus;
        private static object _titlePopup;
        private static MethodInfo _titlePopupBusy, _titleCancelInput;
        private static NetDiscovery.Peer _lanSelected;
        private static string _manualLanIp;
        private static float _roomClock, _openClock, _fitClock, _titleWidth, _titleHeight, _lastTitleSearchAt;
        private static bool _searchPending, _hasTitleSearch, _scanningTitleLan, _showHostPort, _titleInputSuppressed;
        private static int _page, _lanIndex;
        private static NetLobby.Room _selectedTitleRoom, _pendingTitleRoom;
        private static int _pendingTitleRoomGeneration;

        private sealed class TitleRoomRow
        {
            public object Root, Background, Name, Details, Players, Route, Rtt, Join, JoinText;
        }

        private static void BuildTitleLobby()
        {
            _showHostPort = false;
            _titleGroup = Add(_root, ReflectionUtil.FindType("UnityEngine.CanvasGroup"));
            _titleInputSuppressed = false;
            object dim = NewRectGo("TitleLobby.Dimmer", _root);
            RectStretch(dim);
            object blocker = Add(dim, _imageType);
            if (!NativeSkin.SkinBackdrop(blocker)) LobbyColor(blocker, 0, 0, 0, .77f);
            Set(blocker, "raycastTarget", true);

            _titlePanel = LobbyRect("TitleLobby.Panel", _root, 0f, 0f, LobbyWidth, LobbyHeight);
            object bg = Add(_titlePanel, _imageType);
            if (!NativeSkin.SkinPanelImage(bg)) LobbyColor(bg, 27, 30, 33, .99f);
            Set(bg, "raycastTarget", true);
            _titleWidth = _titleHeight = -1;

            LobbyText("TitleLobby.Title", _titlePanel, "联机大厅", 32, -294, 277, 240, 46);
            LobbyText("TitleLobby.PlayerNameLabel", _titlePanel, "昵称", 17, -124, 277, 72, 32);
            _playerNameField = LobbyInput("TitleLobby.PlayerName", _titlePanel, "玩家昵称", 74, 277, 300, 64);
            LobbyButton("TitleLobby.Solo", _titlePanel, "切回单机", 297, 277, 116, 42,
                delegate { StartMode(NetMenuConfig.RoleOff); });
            LobbyButton("TitleLobby.Close", _titlePanel, "×", 392, 277, 44, 42, Hide, size: 23);
            _sections = new object[3];
            _titleTabButtons = new object[3];
            string[] names = { "Browse", "Direct", "Host" };
            string[] tabLabels = { "查找房间", "直接加入", "创建房间" };
            for (int i = 0; i < names.Length; i++)
            {
                TitleTab tab = (TitleTab)i;
                float x = (i - 1) * 278f;
                _titleTabButtons[i] = LobbyButton("TitleLobby.Tab." + names[i], _titlePanel, tabLabels[i], x, 215, 272, 46,
                    delegate { SelectTitleTab(tab); }, size: 18);
                _sections[i] = LobbyRect("TitleLobby." + names[i], _titlePanel, 0f, -45f, ContentWidth, 440f);
            }

            BuildTitleBrowse(_sections[0]);
            BuildTitleDirect(_sections[1]);
            BuildTitleHost(_sections[2]);
            LobbyDivider(_titlePanel, -260);
            _status = LobbyText("TitleLobby.Feedback", _titlePanel, "", 17, 0, -289, 808, 42);
            Set(_status, "enableWordWrapping", true);
            _lobbyRooms.Clear();
            _page = _lanIndex = 0;
            _searchPending = _hasTitleSearch = false;
        }

        private static void BuildTitleBrowse(object parent)
        {
            _searchField = LobbyInput("TitleLobby.SearchInput", parent, "房间名或 6 位房间号", -82, 191, 664, 64,
                delegate { SearchLobby(); });
            _searchButton = LobbyButton("TitleLobby.Search", parent, "搜索", 336, 191, 156, 40,
                delegate { SearchLobby(); }, true);
            _searchStatus = LobbyText("TitleLobby.SearchStatus", parent, "搜索公开房间", 16, 0, 143, ContentWidth, 29);
            _roomRows = new TitleRoomRow[RoomsPerPage];
            for (int i = 0; i < _roomRows.Length; i++)
            {
                int index = i;
                var row = new TitleRoomRow();
                row.Root = LobbyRect("TitleLobby.Room." + i, parent, 0, 97 - i * 67, ContentWidth, 59);
                row.Background = Add(row.Root, _imageType);
                row.Name = LobbyText("TitleLobby.RoomName", row.Root, "", 18, -177, 13, 438, 24);
                row.Details = LobbyText("TitleLobby.RoomDetails", row.Root, "", 15, -177, -13, 438, 23, quiet: true);
                row.Players = LobbyText("TitleLobby.Occupancy", row.Root, "", 17, 95, 0, 84, 32, "Center");
                row.Route = LobbyText("TitleLobby.Route", row.Root, "", 15, 215, 11, 138, 21, "Center");
                row.Rtt = LobbyText("TitleLobby.DirectoryRtt", row.Root, "", 14, 215, -12, 138, 20, "Center", true);
                row.Join = LobbyButton("TitleLobby.Join." + i, row.Root, "加入", 345, 0, 106, 38,
                    delegate { PickLobbyRoom(index); }, out row.JoinText, true);
                _roomRows[i] = row;
            }
            _roomPageText = LobbyText("TitleLobby.Page", parent, "", 15, 263, -184, 72, 36, "Center");
            _previousRooms = LobbyButton("TitleLobby.Previous", parent, "上一页", 169, -184, 98, 37, delegate { MoveRoomPage(-1); });
            _nextRooms = LobbyButton("TitleLobby.Next", parent, "下一页", 364, -184, 98, 37, delegate { MoveRoomPage(1); });
            RenderRoomPage();
        }

        private static void BuildTitleDirect(object parent)
        {
            LobbyText("TitleLobby.ManualLabel", parent, "房间地址", 21, -249, 197, 330, 30);
            LobbyText("TitleLobby.Direct.DirectoryHint", parent, "大厅房间号请在「查找房间」搜索", 15,
                181, 197, 465, 30, "Right", true);
            _ipField = LobbyInput("TitleLobby.DirectInput", parent, "6 位中转码、Steam ID 或 IP:端口",
                -82, 151, 664, 64, delegate { StartMode(NetMenuConfig.RoleJoin); });
            LobbyButton("TitleLobby.Direct.Join", parent, "加入房间", 336, 151, 156, 40,
                delegate { StartMode(NetMenuConfig.RoleJoin); }, true);
            LobbyDivider(parent, 93);
            LobbyText("TitleLobby.Lan.Label", parent, "局域网 / 第三方组网", 23, -222, 50, 384, 34);
            _lanState = LobbyText("TitleLobby.Lan.Status", parent, "", 17, 0, 8, ContentWidth, 33, quiet: true);
            _lanPanel = LobbyRect("TitleLobby.Lan.Room", parent, 0, -56, ContentWidth, 68);
            LobbySection(Add(_lanPanel, _imageType), false);
            _lanName = LobbyText("TitleLobby.Lan.Name", _lanPanel, "", 20, -101, 13, 592, 28);
            _lanDetails = LobbyText("TitleLobby.Lan.Details", _lanPanel, "", 15, -101, -13, 592, 23, quiet: true);
            _lanJoin = LobbyButton("TitleLobby.Lan.Join", _lanPanel, "加入", 333, 0, 122, 40,
                delegate { UseFoundRoom(); }, out _lanJoinText, true);
            _lanRoute = LobbyButton("TitleLobby.Lan.Route", _lanPanel, "地址 1/1", 233, 0, 72, 36,
                CycleLanRoute, out _lanRouteText);
            _lanCount = LobbyText("TitleLobby.Lan.Page", parent, "", 15, 263, -122, 72, 36, "Center");
            _previousLan = LobbyButton("TitleLobby.Lan.Previous", parent, "上一间", 169, -122, 98, 37, delegate { MoveLan(-1); });
            _nextLan = LobbyButton("TitleLobby.Lan.Next", parent, "下一间", 364, -122, 98, 37, delegate { MoveLan(1); });
            LobbyText("TitleLobby.Direct.Mapping", parent, "本机 TCP 端口映射地址格式：127.0.0.1:映射端口", 15,
                0, -183, ContentWidth, 28, quiet: true);
            SetActive(_lanPanel, false);
            SetActive(GoOf(_previousLan), false);
            SetActive(GoOf(_nextLan), false);
            SetActive(GoOf(_lanRoute), false);
        }

        private static void BuildTitleHost(object parent)
        {
            LobbyText("TitleLobby.Host.NameLabel", parent, "房间名称", 21, -249, 197, 330, 30);
            _roomField = LobbyInput("TitleLobby.Host.Name", parent, "留空则使用默认名称",
                -82, 151, 664, NetLobby.MaxNameLength);
            LobbyButton("TitleLobby.Host.Advanced", parent, "连接端口", 336, 151, 156, 40,
                delegate { _showHostPort = !_showHostPort; RefreshHostPort(); }, out _hostAdvancedText);
            LobbyDivider(parent, 93);
            _portRow = LobbyRect("TitleLobby.Host.PortRow", parent, 0, 52, ContentWidth, 80);
            _portLabel = LobbyText("TitleLobby.Host.PortLabel", _portRow, "监听端口", 17, -353, 0, 122, 30);
            _portField = LobbyInput("TitleLobby.Host.Port", _portRow, "7777", -214, 0, 145, 5);
            _portError = LobbyText("TitleLobby.Host.PortError", _portRow, "", 15, -154, -30, 520, 20);
            if (!NativeSkin.SkinAccent(_portError)) LobbyColor(_portError, 234, 164, 130);
            _roomCodeText = LobbyText("TitleLobby.Host.Code", parent, "", 16, 253, 52, 320, 35, "Right", true);

            _publicHost = LobbyButton("TitleLobby.Host.Public", parent, "公开大厅", -312, -13, 204, 42,
                delegate { SelectHostNetwork(true); });
            _lanHost = LobbyButton("TitleLobby.Host.Lan", parent, "局域网 / 第三方组网", -90, -13, 224, 42,
                delegate { SelectHostNetwork(false); });
            _hostNetworkStatus = LobbyText("TitleLobby.Host.NetworkStatus", parent, "", 15, 226, -13, 376, 36, "Right", true);
            LobbyButton("TitleLobby.Host.New", parent, "新游戏", -212, -94, 404, 58,
                delegate { StartHostFromTitle(false); }, true, 21);
            LobbyButton("TitleLobby.Host.Load", parent, "读取存档", 212, -94, 404, 58,
                delegate { StartHostFromTitle(true); }, size: 21);
            LobbyText("TitleLobby.Host.NewNote", parent, "选择城市，建立独立进度。", 16, -212, -145, 380, 32, "Center", true);
            LobbyText("TitleLobby.Host.LoadNote", parent, "加载存档，继续经营原来的基地。", 16, 212, -145, 380, 32, "Center", true);
            LobbyText("TitleLobby.Host.RoomSize", parent, "进图后开放房间  ·  最多 " + NetPeerRegistry.MaxPeers + " 人",
                16, 0, -189, ContentWidth, 32, quiet: true);
            RefreshHostPort();
        }

        private static void SelectHostNetwork(bool publish)
        {
            _draft.LobbyEnabled = publish;
            NativeButtonState.SetSelected(_publicHost, publish);
            NativeButtonState.SetSelected(_lanHost, !publish);
            SetText(_hostNetworkStatus, publish ? "公开房间号，可通过大厅中转" : "不登记大厅，使用局域网或组网 IP 直连");
        }

        private static void RevealTitleLobby()
        {
            SteamBridge.RetryUnavailable();
            SetSiblingLast(GetTransform(_root));
            SetActive(_root, true);
            SetLobbyStatus("");
            _openClock = _fitClock = 0;
            RefreshTitlePopup();
            UpdateTitleInputState(TitleNativePopup());
            SelectTitleTab(_selectedTitleTab);
            RenderRoomPage();
            FitTitleLobby();
        }

        private static void SelectTitleTab(TitleTab tab)
        {
            if (_selectedTitleTab != tab)
            {
                ReleaseTitleErrorFocus();
                _pendingTitleRoom = null;
            }
            _selectedTitleTab = tab;
            for (int i = 0; i < _sections.Length; i++)
            {
                bool selected = (int)tab == i;
                SetActive(_sections[i], selected);
                NativeButtonState.SetSelected(_titleTabButtons[i], selected);
            }
            SetLobbyStatus("");
            SyncTitleScan(PanelOpen && tab == TitleTab.Direct);
            if (tab == TitleTab.Browse && _hasTitleSearch) RenderRoomPage();
            if (tab == TitleTab.Browse && !_hasTitleSearch && PanelOpen && NativeMount.Alive(_titleMenu))
                SearchLobby();
        }

        private static void CancelTitleSearch()
        {
            if (_statusSearchGeneration != 0 && _statusSearchGeneration == _lobbySearchGeneration)
                SetLobbyStatus("");
            lock (LobbySearchGate)
            {
                ++_lobbySearchGeneration;
                RetireTitleSearchLocked(_lobbySearch);
                _lobbySearch = null;
            }
            _pendingTitleRoom = null;
            _selectedTitleRoom = null;
            if (!_hasTitleSearch) return;
            bool wasPending = _searchPending;
            _hasTitleSearch = false;
            _searchPending = false;
            _lobbyRooms.Clear();
            SetLobbyButton(_searchButton, true);
            SetText(_searchStatus, wasPending ? "搜索已取消。" : "搜索公开房间");
            RenderRoomPage();
        }

        private static void RenderRoomPage()
        {
            if (_roomRows == null) return;
            int pages = Math.Max(1, (_lobbyRooms.Count + RoomsPerPage - 1) / RoomsPerPage);
            _page = Math.Max(0, Math.Min(_page, pages - 1));
            for (int i = 0; i < _roomRows.Length; i++)
            {
                TitleRoomRow row = _roomRows[i];
                int index = _page * RoomsPerPage + i;
                bool live = index < _lobbyRooms.Count;
                SetActive(row.Root, live);
                if (!live) continue;
                NetLobby.Room room = _lobbyRooms[index];
                NativeButtonState.SetPointerTarget(row.Join, room);
                string target = TitleRoomTarget(room, out string route);
                bool checking = SameTitleRoom(room, _pendingTitleRoom);
                SetText(row.Name, LobbyInline(room.Name, "未命名房间"));
                string meta = LobbyInline(room.Code, "无房间号");
                if (!string.IsNullOrEmpty(room.City)) meta += "  ·  " + LobbyInline(room.City, "未知城市");
                SetText(row.Details, meta);
                SetText(row.Players, Math.Max(0, room.Players) + " / " + NetPeerRegistry.MaxPeers);
                SetText(row.Route, route);
                SetText(row.Rtt, room.NeedsRecheck ? "待核对" : room.Ping >= 0 ? "大厅 " + room.Ping + " ms" : "");
                SetText(row.JoinText, checking ? "核对中" : target == null ? "不可加入" : "加入");
                SetLobbyButton(row.Join, _pendingTitleRoom == null && target != null);
                bool selected = SameTitleRoom(room, _selectedTitleRoom);
                LobbySection(row.Background, selected);
                NativeButtonState.SetSelected(row.Join, selected);
            }
            SetText(_roomPageText, pages > 1 ? (_page + 1) + " / " + pages : "");
            SetActive(GoOf(_previousRooms), pages > 1);
            SetActive(GoOf(_nextRooms), pages > 1);
            SetLobbyButton(_previousRooms, _page > 0);
            SetLobbyButton(_nextRooms, _page + 1 < pages);
        }

        private static void MoveRoomPage(int direction)
        {
            _pendingTitleRoom = null;
            SetLobbyStatus("");
            _page += direction;
            RenderRoomPage();
            if (_searchPending && _lobbySearch != null)
                _lobbySearch.Anchor = _page * RoomsPerPage < _lobbyRooms.Count ? _lobbyRooms[_page * RoomsPerPage] : null;
        }

        private static string TitleRoomTarget(NetLobby.Room room, out string route)
        {
            if (room.HasRelay && NetMenuConfig.IsRelayCode(room.Relay))
            { route = "服务器中转"; return room.Relay; }
            if (room.IsCloudflare && NetLobby.ValidCode(room.Code)
                && CloudflareSignalingClient.IsValidSignalEndpoint(room.SignalUrl))
            { route = "Cloudflare P2P"; return room.Code; }
            if (room.HasSteam && SteamBridge.Available && NetMenuConfig.IsSteamId(room.SteamId))
            { route = "Steam"; return room.SteamId; }
            if (NetMenuConfig.RemoteIp(room.Ip) && NetMenuConfig.ValidPort(room.Port))
            { route = "IP 直连"; return room.Ip; }
            route = "暂无连接入口";
            return null;
        }

        private static string PickLobbyRoom(int row)
        {
            int index = _page * RoomsPerPage + row;
            if (!PanelOpen || TitleNativePopup() || _selectedTitleTab != TitleTab.Browse || row < 0
                || row >= RoomsPerPage || index >= _lobbyRooms.Count) return null;
            if (_pendingTitleRoom != null) return null;
            NetLobby.Room room = _lobbyRooms[index];
            var pressed = NativeButtonState.TakePointerTarget(_roomRows[row].Join) as NetLobby.Room;
            if (pressed != null && !SameTitleRoom(pressed, room))
                return TitleError("房间列表已更新，请重新选择要加入的房间。");
            _selectedTitleRoom = room;
            float observed = room.ObservedAt >= 0f ? room.ObservedAt : _lastTitleSearchAt;
            if (room.NeedsRecheck || UnityEngine.Time.unscaledTime - observed >= TitleSearchFreshSeconds)
            {
                _pendingTitleRoom = new NetLobby.Room { WorldId = room.WorldId, RoomId = room.RoomId, Code = room.Code,
                    Ip = room.Ip, Port = room.Port, SteamId = room.SteamId, Relay = room.Relay,
                    SignalUrl = room.SignalUrl, Transport = room.Transport };
                if (!_searchPending) BeginTitleSearch(_titleSearchQuery, true);
                _pendingTitleRoomGeneration = _lobbySearchGeneration;
                RenderRoomPage();
                return TitleError("正在核对房间，确认后自动加入。", _lobbySearchGeneration);
            }
            return JoinSelectedTitleRoom(room);
        }

        private static string JoinSelectedTitleRoom(NetLobby.Room room)
        {
            string target = TitleRoomTarget(room, out _);
            if (target == null) return TitleError("该房间没有可用的连接入口。");
            return JoinFromTitle(target, TitleJoinPort(room), room);
        }

        private static int TitleJoinPort(NetLobby.Room room)
        {
            // Cloudflare rooms are addressed by room code and have no TCP port.
            // A non-zero placeholder keeps the shared draft validator/config path intact.
            return room != null && room.IsCloudflare ? DefaultTitlePort : room == null ? 0 : room.Port;
        }

        private static bool SameTitleRoom(NetLobby.Room first, NetLobby.Room second)
        {
            if (first == null || second == null) return false;
            if (!string.IsNullOrEmpty(first.RoomId) || !string.IsNullOrEmpty(second.RoomId)
                || !string.IsNullOrEmpty(first.WorldId) || !string.IsNullOrEmpty(second.WorldId))
                return first.RoomId == second.RoomId && first.WorldId == second.WorldId;
            return first.Code == second.Code && first.Ip == second.Ip && first.Port == second.Port
                && first.SteamId == second.SteamId && first.Relay == second.Relay
                && first.SignalUrl == second.SignalUrl && first.Transport == second.Transport;
        }

        private static void ContinueTitleRoomJoin(TitleLobbySearch search, bool finished)
        {
            if (_pendingTitleRoom == null || search.Generation != _pendingTitleRoomGeneration || TitleNativePopup()) return;
            NetLobby.Room matched = search.Found.Find(room => SameTitleRoom(room, _pendingTitleRoom));
            if (matched == null && !finished) return;
            _pendingTitleRoom = null;
            if (matched == null)
                TitleError(search.Answered == 0 || _lobbyRooms.Exists(r => r.NeedsRecheck && SameTitleRoom(r, _selectedTitleRoom))
                    ? "暂时无法核对房间，请重试加入。" : "房间已离线或身份已变化，请重新选择。");
            else JoinSelectedTitleRoom(matched);
            RenderRoomPage();
        }

        private static void SyncTitleScan(bool active)
        {
            if (_scanningTitleLan == active) return;
            _scanningTitleLan = active;
            if (!active) { NetDiscovery.StopScan(); _lanSelected = null; _manualLanIp = null; return; }
            NetDiscovery.StartScan();
            _roomClock = 0;
            RenderTitleLan(NetDiscovery.Peers());
        }

        public static void TickRooms(float dt)
        {
            if (!_scanningTitleLan) return;
            if (!PanelOpen) { SyncTitleScan(false); return; }
            _roomClock += dt;
            if (_roomClock < 1f) return;
            _roomClock = 0;
            RenderTitleLan(NetDiscovery.Peers());
        }

        private static void MoveLan(int direction)
        {
            _lanIndex += direction;
            _lanSelected = null;
            SetLobbyStatus("");
            RenderTitleLan(NetDiscovery.Peers());
        }

        private static bool SameLanRoom(NetDiscovery.Peer a, NetDiscovery.Peer b)
        {
            if (a == null || b == null || a.Port != b.Port) return false;
            if (!string.IsNullOrEmpty(a.RoomId) || !string.IsNullOrEmpty(b.RoomId)
                || !string.IsNullOrEmpty(a.WorldId) || !string.IsNullOrEmpty(b.WorldId))
                return a.WorldId == b.WorldId && a.RoomId == b.RoomId;
            return a.Ip == b.Ip;
        }

        private static void RenderTitleLan(List<NetDiscovery.Peer> peers)
        {
            if (peers == null) peers = new List<NetDiscovery.Peer>();
            peers.RemoveAll(peer => peer != null && !NetDiscovery.GameBuildCompatible(peer));
            foreach (NetDiscovery.Peer peer in peers)
            {
                if (peer.Routes == null) peer.Routes = new List<string>();
                if (!string.IsNullOrEmpty(peer.Ip) && !peer.Routes.Contains(peer.Ip)) peer.Routes.Add(peer.Ip);
                NetDiscovery.SortRoutes(peer.Routes);
                if (peer.Routes.Count > 0) peer.Ip = peer.Routes[0];
            }
            int remembered = peers.FindIndex(peer => SameLanRoom(peer, _lanSelected));
            if (remembered < 0) _manualLanIp = null;
            _lanIndex = Math.Max(0, Math.Min(remembered >= 0 ? remembered : _lanIndex, peers.Count - 1));
            _lanSelected = peers.Count == 0 ? null : peers[_lanIndex];
            // Only a player-selected adapter can outlive a missing beacon. Automatic routes follow discovery.
            if (_manualLanIp != null)
            {
                _lanSelected.Ip = _manualLanIp;
                if (!_lanSelected.Routes.Contains(_manualLanIp)) _lanSelected.Routes.Add(_manualLanIp);
            }
            SetText(_lanState, peers.Count == 0 ? "尚未发现房间。已组网可直接输入房主的虚拟 IP 和端口。" : "已发现 " + peers.Count + " 间房间");
            SetActive(_lanPanel, _lanSelected != null);
            SetActive(GoOf(_previousLan), peers.Count > 1);
            SetActive(GoOf(_nextLan), peers.Count > 1);
            SetLobbyButton(_previousLan, _lanIndex > 0);
            SetLobbyButton(_nextLan, _lanIndex + 1 < peers.Count);
            SetText(_lanCount, peers.Count > 1 ? (_lanIndex + 1) + " / " + peers.Count : "");
            RenderSelectedLan();
        }

        private static void RenderSelectedLan()
        {
            if (_lanSelected == null) return;
            NativeButtonState.SetPointerTarget(_lanJoin, _lanSelected);
            SetText(_lanName, LobbyInline(_lanSelected.Room, "未命名房间"));
            string city = LobbyInline(_lanSelected.City, "");
            SetText(_lanDetails, _lanSelected.Ip + ":" + _lanSelected.Port
                + "  ·  " + Math.Max(0, _lanSelected.Players) + " / " + NetPeerRegistry.MaxPeers
                + (city.Length == 0 ? "" : "  ·  " + city)
                + (_lanSelected.Routes.Count > 1 ? "  ·  " + _lanSelected.Routes.Count + " 个网络地址" : ""));
            SetLobbyButton(_lanJoin, true);
            SetText(_lanJoinText, "加入");
            SetActive(GoOf(_lanRoute), _lanSelected.Routes.Count > 1);
            int routeIndex = _lanSelected.Routes.IndexOf(_lanSelected.Ip);
            SetText(_lanRouteText, "地址 " + Math.Max(1, routeIndex + 1) + "/" + _lanSelected.Routes.Count);
            SetLobbyButton(_lanRoute, _lanSelected.Routes.Count > 1);
        }

        private static void CycleLanRoute()
        {
            if (_lanSelected == null || _lanSelected.Routes.Count < 2) return;
            int current = _lanSelected.Routes.IndexOf(_lanSelected.Ip);
            int next = (current + 1 + _lanSelected.Routes.Count) % _lanSelected.Routes.Count;
            NetDiscovery.Peer selected = new NetDiscovery.Peer
            {
                Ip = _lanSelected.Routes[next], Room = _lanSelected.Room, Port = _lanSelected.Port,
                City = _lanSelected.City, WorldId = _lanSelected.WorldId, RoomId = _lanSelected.RoomId,
                Players = _lanSelected.Players, Routes = new List<string>(_lanSelected.Routes)
            };
            _lanSelected = selected;
            _manualLanIp = selected.Ip;
            RenderSelectedLan();
        }

        public static string UseFoundRoom()
        {
            var pressed = NativeButtonState.TakePointerTarget(_lanJoin) as NetDiscovery.Peer;
            if (pressed != null && !SameLanRoom(pressed, _lanSelected))
                return TitleError("局域网房间已变化，请重新选择。");
            List<NetDiscovery.Peer> peers = NetDiscovery.Peers();
            NetDiscovery.Peer peer = peers.Find(p => SameLanRoom(p, _lanSelected));
            if (peer == null)
            {
                RenderTitleLan(peers);
                return TitleError("这间局域网房间已经离线，请重新选择。");
            }
            if (!NetDiscovery.GameBuildCompatible(peer))
            {
                RenderTitleLan(peers);
                return TitleError("这间局域网房间使用另一游戏版本，请双方使用相同游戏构建后再加入。");
            }
            string target = _manualLanIp ?? peer.Ip;
            var routes = new List<string>();
            if (!string.IsNullOrEmpty(target)) routes.Add(target);
            if (peer.Routes != null)
                foreach (string route in peer.Routes)
                    if (!string.IsNullOrEmpty(route) && !routes.Contains(route)) routes.Add(route);
            NetDiscovery.SortRoutes(routes);
            var room = new NetLobby.Room { WorldId = peer.WorldId, RoomId = peer.RoomId,
                Ip = target, Port = peer.Port, DirectRoutes = routes };
            return JoinFromTitle(target, peer.Port, room);
        }

        private static void RefreshHostPort()
        {
            SetActive(_portRow, _showHostPort);
            SetText(_hostAdvancedText, _showHostPort ? "收起端口" : "连接端口");
        }

        private static object LobbyRect(string name, object parent, float x, float y, float w, float h)
        {
            object go = NewRectGo(name, parent);
            Rect(go, x, y, w, h);
            return go;
        }

        private static object LobbyText(string name, object parent, string value, int size, float x, float y, float w, float h,
            string alignment = "Left", bool quiet = false)
        {
            object label = Text(parent, value, size, x, y, w, h, alignment);
            SetName(GoOf(label), name);
            Set(label, "richText", false);
            Set(label, "enableWordWrapping", false);
            if (!NativeSkin.SkinTextColor(label)) LobbyColor(label, 226, 230, 225);
            if (quiet) Set(label, "alpha", .8f);
            return label;
        }

        private static void LobbySection(object image, bool selected)
        {
            if (!NativeSkin.SkinSection(image, selected)) LobbyColor(image, 36, 40, 43);
            Set(image, "raycastTarget", false);
        }

        private static void LobbyColor(object target, int r, int g, int b, float a = 1f)
        {
            SetColor(target, "color", r / 255f, g / 255f, b / 255f, a);
        }

        private static void LobbyDivider(object parent, float y)
        {
            object line = Add(LobbyRect("TitleLobby.Divider", parent, 0, y, ContentWidth, 1), _imageType);
            if (!NativeSkin.SkinDivider(line)) LobbyColor(line, 79, 86, 86, .7f);
            Set(line, "raycastTarget", false);
        }

        private static object LobbyButton(string name, object parent, string value, float x, float y, float w, float h,
            Action onClick, bool primary = false, int size = 16)
        {
            return LobbyButton(name, parent, value, x, y, w, h, onClick, out _, primary, size);
        }

        private static bool AcceptTitleInput(object owner, object control)
        {
            return ReferenceEquals(owner, _root) && PanelOpen && !_titleInputSuppressed && !TitleNativePopup()
                && ActiveGo(GoOf(control)) && !Equals(Get(control, "interactable"), false);
        }

        private static object LobbyButton(string name, object parent, string value, float x, float y, float w, float h,
            Action onClick, out object label, bool primary = false, int size = 16)
        {
            object go = LobbyRect(name, parent, x, y, w, h);
            object img = Add(go, _imageType);
            if (!NativeSkin.SkinButtonImage(img))
            {
                if (primary) LobbyColor(img, 74, 65, 47);
                else LobbyColor(img, 48, 54, 56);
                Set(img, "raycastTarget", true);
            }
            label = LobbyText(name + ".Label", go, value, size, 0, 0, w - 12, h - 6, "Center");
            object button = Add(go, _buttonType);
            Set(button, "targetGraphic", img);
            object owner = _root;
            if (!BindClick(button, delegate { if (AcceptTitleInput(owner, button)) onClick(); }))
                throw new InvalidOperationException("cannot bind " + name);
            NativeTypography.RegisterControl(button, h, _titleTextScale);
            NativeButtonState.Attach(button, img, label, false, primary);
            return button;
        }

        private static void SetLobbyButton(object button, bool enabled)
        {
            if (button != null && !(Get(button, "interactable") is bool current && current == enabled))
                NativeButtonState.SetEnabled(button, enabled);
        }

        private static object LobbyInput(string name, object parent, string placeholder,
            float x, float y, float w, int limit, Action submit = null)
        {
            object input = InputBox(parent, placeholder, x, y, w);
            SetName(GoOf(input), name);
            Set(input, "characterLimit", limit);
            NativeTypography.Register(Get(input, "textComponent"), 17f, _titleTextScale);
            NativeTypography.Register(Get(input, "placeholder"), 17f, _titleTextScale);
            if (submit != null)
            {
                object evt = Get(input, "onSubmit");
                MethodInfo add = evt?.GetType().GetMethod("AddListener");
                if (add != null)
                {
                    object owner = _root;
                    Action<string> handler = delegate { if (AcceptTitleInput(owner, input)) submit(); };
                    add.Invoke(evt, new object[] { Delegate.CreateDelegate(add.GetParameters()[0].ParameterType, handler.Target, handler.Method) });
                }
            }
            return input;
        }

        private static string LobbyInline(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            var text = new StringBuilder(Math.Min(value.Length, 160));
            for (int i = 0; i < value.Length && text.Length < 160; i++)
            {
                char ch = value[i];
                if (char.IsControl(ch) || ch == '\u2028' || ch == '\u2029') text.Append(' ');
                else if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                { text.Append(ch); text.Append(value[++i]); }
                else if (char.IsSurrogate(ch)) continue;
                else if ((ch < '\u202a' || ch > '\u202e') && (ch < '\u2066' || ch > '\u2069')) text.Append(ch);
            }
            string result = text.ToString().Trim();
            return result.Length == 0 ? fallback : result;
        }

        private static int _statusSearchGeneration;

        private static void SetLobbyStatus(string text, int searchGeneration = 0)
        {
            _statusSearchGeneration = searchGeneration;
            SetText(_status, text);
        }

        private static string TitleError(string text, int searchGeneration = 0)
        {
            SetLobbyStatus(text, searchGeneration);
            if (!PanelOpen) NetPatches.PushNotice(text, 10f);
            return text;
        }

        internal static bool ReturnToTitleLobby(string feedback)
        {
            if (!NativeMount.Alive(_titleMenu)) return false;
            NetMenus.Close();
            Show();
            if (!PanelOpen) return false;
            SetLobbyStatus(feedback);
            return true;
        }

        private static void FitTitleLobby()
        {
            if (_titlePanel == null) return;
            object client = Get(GetTransform(_root), "rect");
            if (!(Get(client, "width") is float width) || !(Get(client, "height") is float height)
                || width <= 1f || height <= 1f || width == _titleWidth && height == _titleHeight) return;
            _titleWidth = width;
            _titleHeight = height;
            float scale = Math.Min(1f, Math.Min(width / (LobbyWidth + 32f), height / (LobbyHeight + 32f)));
            Set(GetTransform(_titlePanel), "localScale", new UnityEngine.Vector3(scale, scale, 1f));
            _titleTextScale = scale;
            NativeTypography.Apply(_titlePanel, _textType, scale, _buttonType);
        }

        private static void DestroyTitleRoot(object root)
        {
            if (root is UnityEngine.Object go) UnityEngine.Object.Destroy(go);
        }

        private static bool ActiveGo(object go)
        {
            if (!NativeMount.Alive(go)) return false;
            return (Get(go, "activeInHierarchy") as bool? ?? Get(go, "activeSelf") as bool?) != false;
        }

        private static bool TitleInputFocused()
        {
            return Get(_playerNameField, "isFocused") is bool player && player
                || Get(_searchField, "isFocused") is bool search && search
                || Get(_ipField, "isFocused") is bool ip && ip
                || Get(_roomField, "isFocused") is bool name && name
                || Get(_portField, "isFocused") is bool port && port;
        }

        private static void RefreshTitlePopup()
        {
            const BindingFlags member = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
            _titlePopup = _titleMenu?.GetType().GetField("_decisionPopupController", member)?.GetValue(_titleMenu);
            _titlePopupBusy = _titlePopup?.GetType().GetMethod("IsLockedOrHasActivePopup", Type.EmptyTypes);
        }

        private static bool TitleNativePopup()
        {
            if (_titlePopupBusy == null || !NativeMount.Alive(_titlePopup)) return false;
            try { return _titlePopupBusy.Invoke(_titlePopup, null) is bool busy && busy; }
            catch (Exception) { return false; }
        }

        private static void UpdateTitleInputState(bool blocked)
        {
            if (blocked == _titleInputSuppressed) return;
            _titleInputSuppressed = blocked;
            if (blocked) ReleaseTitleErrorFocus();
            Set(_titleGroup, "alpha", blocked ? 0f : 1f);
            Set(_titleGroup, "blocksRaycasts", !blocked);
            Set(_titleGroup, "interactable", !blocked);
        }

        private static NetMenuConfig.Draft TitleDraft(string role)
        {
            return new NetMenuConfig.Draft
            {
                Role = role, HostIp = _draft.HostIp, Port = _draft.Port, RoomName = _draft.RoomName,
                LobbyEnabled = _draft.LobbyEnabled,
                PlayerName = GetInput(_playerNameField, _draft.PlayerName).Trim()
            };
        }

        private static string ValidateTitleDraft(NetMenuConfig.Draft draft)
        {
            NetMenuConfig.ValidationError error = NetMenuConfig.Validate(draft);
            bool hostPort = error?.Field == NetMenuConfig.DraftField.Port && draft.Role == NetMenuConfig.RoleHost;
            SetText(_portLabel, hostPort ? "端口有误" : "监听端口");
            SetText(_portError, hostPort ? "请输入 1 到 65535 的端口。" : "");
            if (error == null) return null;
            object focus = null;
            if (hostPort)
            {
                if (_selectedTitleTab != TitleTab.Host) SelectTitleTab(TitleTab.Host);
                _showHostPort = true;
                RefreshHostPort();
                focus = _portField;
            }
            else if (error.Field == NetMenuConfig.DraftField.RoomName) focus = _roomField;
            else if (error.Field == NetMenuConfig.DraftField.HostIp || error.Field == NetMenuConfig.DraftField.Port) focus = _ipField;
            if (focus != null && PanelOpen && !TitleNativePopup())
            {
                ReleaseTitleErrorFocus();
                _titleErrorFocus = focus;
                focus.GetType().GetMethod("ActivateInputField", Type.EmptyTypes)?.Invoke(focus, null);
            }
            return TitleError(error.Message);
        }

        private static void ReleaseTitleErrorFocus()
        {
            object input = _titleErrorFocus;
            _titleErrorFocus = null;
            if (input == null) return;
            foreach (MethodInfo method in input.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (method.Name == "DeactivateInputField")
                {
                    int count = method.GetParameters().Length;
                    if (count <= 1) { method.Invoke(input, count == 0 ? null : new object[] { false }); break; }
                }
        }

        private static string DirectTarget() { return GetInput(_ipField, _draft.HostIp).Trim(); }

        private static string DirectDraftAddress(int joinPort)
        {
            if (_draft.HostIp == "127.0.0.1") return "";
            return joinPort != DefaultTitlePort && NetMenuConfig.ValidIp(_draft.HostIp)
                ? _draft.HostIp + ":" + joinPort : _draft.HostIp;
        }

        private static bool SplitTitleAddress(ref string target, ref int port)
        {
            string value = target.Trim().Replace('：', ':');
            int delimiter = value.LastIndexOf(':');
            if (delimiter <= 0) { target = value; return false; }
            string host = value.Substring(0, delimiter).Trim();
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
            if (!NetMenuConfig.ValidIp(host)) { target = value; return false; }
            target = host;
            if (!int.TryParse(value.Substring(delimiter + 1).Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out port)) port = -1;
            return true;
        }

        private static void ReadDirectAddress(NetMenuConfig.Draft draft, string target, int port)
        {
            draft.HostIp = target;
            draft.Port = port;
            draft.LocalPortMapping = SplitTitleAddress(ref draft.HostIp, ref draft.Port) && draft.HostIp == "127.0.0.1";
        }

        private static string JoinFromTitle(string target, int port, NetLobby.Room room)
        {
            string busy = NetPatches.SessionRequestRefusal(NetMenuConfig.RoleJoin);
            if (busy != null) return TitleError(busy);
            var join = TitleDraft(NetMenuConfig.RoleJoin);
            if (room == null) ReadDirectAddress(join, target, port);
            else { join.HostIp = target; join.Port = port; }
            string refusal = ValidateTitleDraft(join);
            if (refusal != null) return refusal;
            string error = WriteConfig(join);
            if (error != null) { _draft = join; if (_root != null) RevealTitleLobby(); return TitleError(error); }
            if (room == null) NetMenuConfig.ClearLobbySelection();
            else NetMenuConfig.RememberRoom(join.HostIp, join.Port, room);
            _draft = join;
            NetPatches.RequestSession(NetMenuConfig.RoleJoin);
            Hide();
            NetMenus.Open();
            ModPackLog.Info("menu start mode=join -> connect before loading a city");
            return null;
        }

        private static object _titleLoadWindow;
        private static string _titleSavePath;
        private static object _titleSaveInfo;
        private static bool _titleHostNewGame, _titleSaveHooksReady, _titleLoadDispatch;

        private static void ApplyTitleInputAndLoadHooks()
        {
            const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type keyboard = ReflectionUtil.FindType("GameInput.MainMenuKeyboardController");
            _titleCancelInput = keyboard?.GetMethod("IsCancelAction", instance);
            PatchTitle(keyboard?.GetMethod("KeyboardUpdate", instance), nameof(TitleKeyboardPrefix));
            bool cancel = PatchTitle(_menuType.GetMethod("OnChildPanelClose", instance), nameof(TitleCloseLoadPrefix))
                && PatchTitle(_menuType.GetMethod("ChangeWindowState", instance), nameof(TitleCloseLoadPrefix));
            Type save = ReflectionUtil.FindType("SaveInfo");
            if (save == null) return;
            Type[] args = { typeof(string), save };
            bool choose = PatchTitle(ReflectionUtil.FindType("UI.EscMenu.LoadWindow")?.GetMethod("LoadPath", args), nameof(TitleLoadPathPrefix));
            bool validate = PatchTitle(ReflectionUtil.FindType("SaveValidator")?.GetMethod("TryRun", args), nameof(TitleSaveValidationPrefix));
            bool load = PatchTitle(ReflectionUtil.FindType("SaveHandler")?.GetMethod("RunLoadMap", args), nameof(TitleRunLoadPostfix), false);
            _titleSaveHooksReady = cancel && choose && validate && load;
        }

        private static bool PatchTitle(MethodInfo source, string handler, bool prefix = true)
        {
            if (source == null) return false;
            var patch = new HarmonyMethod(typeof(MenuInject).GetMethod(handler, BindingFlags.Static | BindingFlags.NonPublic));
            if (prefix) Harmony.Patch(source, patch, null);
            else Harmony.Patch(source, null, patch);
            return true;
        }

        private static bool TitleKeyboardPrefix(object __instance)
        {
            if (!PanelOpen || TitleNativePopup()) return true;
            if (_openClock >= .2f && !TitleInputFocused())
            {
                try
                {
                    if (_titleCancelInput?.Invoke(__instance, null) is bool cancel && cancel) Hide();
                }
                catch (Exception e)
                {
                    _titleCancelInput = null;
                    ModPackLog.Warn("title cancel input unavailable: " + ModPackLog.Detail(e));
                }
            }
            return false;
        }

        private static void TitleCloseLoadPrefix() { _titleLoadWindow = null; }

        private static void ReadTitleHostFields(NetMenuConfig.Draft draft)
        {
            draft.RoomName = GetInput(_roomField, _draft.RoomName).Trim();
            if (!int.TryParse(GetInput(_portField, _draft.Port.ToString()), out draft.Port))
                draft.Port = -1;
        }

        private static string StartHostFromTitle(bool fromSave)
        {
            string busy = NetPatches.SessionRequestRefusal(NetMenuConfig.RoleHost);
            if (busy != null) return TitleError(busy);
            object menu = NativeMount.Alive(_titleMenu) ? _titleMenu : FindLiveMainMenu();
            MethodInfo open = TitleHostTransition(menu, fromSave);
            object loadWindow = fromSave ? Get(menu, "_loadWindow") : null;
            if (open == null || fromSave && (!_titleSaveHooksReady || !NativeMount.Alive(loadWindow)))
                return TitleError(fromSave ? "无法打开联机读档。请选择新游戏或返回主菜单重试。" : "无法打开城市选择。请返回主菜单重试。");
            var host = TitleDraft(NetMenuConfig.RoleHost);
            ReadTitleHostFields(host);
            string refusal = ValidateTitleDraft(host);
            if (refusal != null) return refusal;
            string error = WriteConfig(host);
            if (error != null) { _draft = host; if (_root != null) RevealTitleLobby(); return TitleError(error); }
            if (!NativeMount.Alive(menu) || _titleMenu != null && !ReferenceEquals(menu, _titleMenu)
                || fromSave && (!_titleSaveHooksReady || !NativeMount.Alive(loadWindow) || !ReferenceEquals(Get(menu, "_loadWindow"), loadWindow)))
                return TitleError("主菜单已更新，请重新打开联机大厅后重试。");
            _draft = host;
            try
            {
                Hide();
                open.Invoke(menu, null);
                if (fromSave)
                {
                    if (!ActiveGo(GoOf(loadWindow)))
                    {
                        Show();
                        return TitleError("游戏尚未允许读取存档，请稍后重试。");
                    }
                    _titleLoadWindow = loadWindow;
                }
                else
                {
                    NetPatches.RequestSession(NetMenuConfig.RoleHost);
                    _titleHostNewGame = true;
                }
                return null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("title host transition: " + ModPackLog.Detail(e));
                Show();
                return TitleError("未能打开游戏的" + (fromSave ? "存档列表" : "城市选择") + "。请重试。");
            }
        }

        private static MethodInfo TitleHostTransition(object menu, bool fromSave)
        {
            return menu?.GetType().GetMethod(fromSave ? "LoadGame" : "ShowCitySearch",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        }

        private static void TitleLoadPathPrefix(object __instance, string __0, object __1)
        {
            if (!ReferenceEquals(__instance, _titleLoadWindow) || !ActiveGo(GoOf(__instance))) return;
            _titleLoadWindow = null;
            _titleSavePath = __0;
            _titleSaveInfo = __1;
            _titleLoadDispatch = true;
        }

        private static void TitleSaveValidationPrefix(string __0, object __1)
        {
            if (!_titleLoadDispatch || !IsTitleSave(__0, __1))
            {
                _titleLoadWindow = null;
                _titleSavePath = null;
                _titleSaveInfo = null;
            }
            _titleLoadDispatch = false;
        }

        private static void TitleRunLoadPostfix(string __0, object __1)
        {
            if (!IsTitleSave(__0, __1)) return;
            _titleSavePath = null;
            _titleSaveInfo = null;
            NetPatches.RequestSession(NetMenuConfig.RoleHost);
        }

        private static bool IsTitleSave(string path, object data)
        {
            return _titleSavePath != null && string.Equals(_titleSavePath, path, StringComparison.OrdinalIgnoreCase)
                && ReferenceEquals(_titleSaveInfo, data);
        }

        private static void CancelTitleNewGame()
        {
            if (_titleHostNewGame && NetPatches.PendingSession == NetMenuConfig.RoleHost)
                NetPatches.CancelPendingSession();
            _titleHostNewGame = false;
        }

        private static void ClearTitleHostFlow()
        {
            CancelTitleNewGame();
            _titleLoadWindow = null;
            _titleSavePath = null;
            _titleSaveInfo = null;
            _titleSaveHooksReady = _titleLoadDispatch = false;
        }
    }
}
