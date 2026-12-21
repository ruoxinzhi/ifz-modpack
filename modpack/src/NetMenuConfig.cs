using System;
using System.Collections.Generic;
using System.IO;

namespace IFZ.ModPack
{
    /// <summary>
    /// Pure configuration logic behind the in-game multiplayer menu. No Unity, no JSON lib
    /// in the rule layer - it produces/reads a tiny dictionary the UI shell serializes, so
    /// every rule (IP validation, role semantics, what may be written) is asserted offline.
    ///
    /// The GUI writes the same IFZ.ModPack/modpack.json the wizard writes, then applies
    /// those changes to the live multiplayer module or reloads when switching modes.
    /// </summary>
    public static class NetMenuConfig
    {
        private static readonly Dictionary<string, string> LobbyRelayFallbacks =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static string _selectedTarget = "";
        private static int _selectedPort;
        private static NetLobby.Room _selectedRoom;

        public static void RememberRoom(string target, int port, NetLobby.Room room)
        {
            ClearLobbySelection();
            _selectedTarget = (target ?? "").Trim(); _selectedPort = port;
            if (room == null) return;
            _selectedRoom = new NetLobby.Room
            {
                Code = room.Code, Name = room.Name, Ip = room.Ip, Port = room.Port,
                DirectRoutes = new List<string>(room.DirectRoutes ?? new List<string>()),
                SteamId = room.SteamId, Relay = room.Relay, WorldId = room.WorldId,
                RoomId = room.RoomId, SignalUrl = room.SignalUrl, Transport = room.Transport,
                Players = room.Players, MaxPlayers = room.MaxPlayers,
                ModVersion = room.ModVersion, Protocol = room.Protocol,
                GameBuild = room.GameBuild, Age = room.Age, Ping = room.Ping
            };
            if (!string.IsNullOrEmpty(room.Ip) && !_selectedRoom.DirectRoutes.Contains(room.Ip))
                _selectedRoom.DirectRoutes.Add(room.Ip);
            NetDiscovery.SortRoutes(_selectedRoom.DirectRoutes);
            _selectedRoom.MergeSources(room);
            if (IsSteamId(target)) RememberLobbyRoute(target, room.Relay);
        }

        public static NetLobby.Room SelectedRoomFor(string target, int port)
        {
            return string.Equals((target ?? "").Trim(), _selectedTarget, StringComparison.OrdinalIgnoreCase)
                && port == _selectedPort ? _selectedRoom : null;
        }

        public static void ClearLobbySelection()
        {
            _selectedTarget = ""; _selectedPort = 0; _selectedRoom = null;
            LobbyRelayFallbacks.Clear();
        }
        public const string RoleHost = "host";
        public const string RoleJoin = "join";
        public const string RoleOff = "off";

        /// <summary>What the panel collects: role, guest's host IP and port, player name, room name.</summary>
        public sealed class Draft
        {
            // Host is the common case and matches the 开始联机 action. Defaulting to Off
            // while the action silently forced Host made the panel lie about the outcome.
            public string Role = RoleHost;
            // Empty, not 127.0.0.1: a guest who left the address blank used to pass the
            // format check and then dial their own machine, which looks like "联机坏了".
            public string HostIp = "";
            // Set only by explicit manual input. Never inferred from a listing or the shipped default.
            internal bool LocalPortMapping;
            public int Port = 7777;
            public string PlayerName = "";
            public bool LobbyEnabled = true;
            /// <summary>房间名：开房时注册到大厅，别人按它搜索。留空用默认名。</summary>
            public string RoomName = "";
        }

        public enum DraftField { None, Role, HostIp, Port, RoomName }

        public sealed class ValidationError
        {
            public readonly DraftField Field;
            public readonly string Message;
            public ValidationError(DraftField field, string message) { Field = field; Message = message; }
        }

        /// <summary>Require dotted decimal so a TCP client cannot parse an octet as octal.</summary>
        private static bool TryIp(string text, out System.Net.IPAddress ip)
        {
            string value = (text ?? "").Trim();
            return System.Net.IPAddress.TryParse(value, out ip)
                && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.ToString() == value;
        }

        public static bool ValidIp(string text) { return TryIp(text, out _); }

        internal static bool RemoteIp(string text)
        {
            if (!TryIp(text, out var ip)) return false;
            int first = ip.GetAddressBytes()[0];
            return first > 0 && first != 127 && first < 224;
        }

        /// <summary>房间名校验复用协议层，保持 UI 与服务器同一套规则。</summary>
        public static bool ValidRoomName(string name) { return NetLobby.ValidRoomName(name); }

        /// <summary>
        /// A join box accepts either an IPv4 literal or a SteamID (15-20 digits). A Steam id
        /// means the guest tries Steam P2P first: Steam punches the hole and relays when it
        /// cannot, so the host needs no port forward.
        /// </summary>
        public static bool IsSteamId(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            if (t.Length < 15 || t.Length > 20) return false;
            for (int i = 0; i < t.Length; i++)
                if (t[i] < '0' || t[i] > '9') return false;
            ulong parsed;
            return ulong.TryParse(t, out parsed) && parsed != 0;
        }

        public static bool ValidPort(int port) { return port >= 1 && port <= 65535; }

        /// <summary>
        /// 6 位、与大厅房间号同一套字符表。地址栏填它 = 走服务器中转：
        /// 没有 Steam、房主也不能开端口时的兜底。每个房间最多 7 位客机。
        /// </summary>
        public static bool IsRelayCode(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim().ToUpperInvariant();
            if (t.Length != NetLobby.CodeLength) return false;
            for (int i = 0; i < t.Length; i++)
                if (NetLobby.CodeChars.IndexOf(t[i]) < 0) return false;
            return true;
        }

        /// <summary>Remember the relay advertised by the room row selected for this Steam id.</summary>
        public static void RememberLobbyRoute(string steamId, string relayCode)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            if (string.IsNullOrEmpty(relayCode)) LobbyRelayFallbacks.Remove(steamId.Trim());
            else LobbyRelayFallbacks[steamId.Trim()] = relayCode.Trim().ToUpperInvariant();
        }

        /// <summary>Return the selected room's relay fallback, never another room's.</summary>
        public static string RelayFallbackFor(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return "";
            string relay;
            return LobbyRelayFallbacks.TryGetValue(steamId.Trim(), out relay) ? relay : "";
        }

        /// <summary>
        /// A draft is committable when a role is chosen and, for a guest, the host address
        /// is a valid IPv4 literal. Host/off need no address: a host only listens on a port.
        /// </summary>
        public static string Refusal(Draft d)
        {
            return Validate(d)?.Message;
        }

        public static ValidationError Validate(Draft d)
        {
            if (d == null) return new ValidationError(DraftField.None, "没有配置");
            if (d.Role != RoleHost && d.Role != RoleJoin && d.Role != RoleOff)
                return new ValidationError(DraftField.Role, "没选模式");
            // The join box takes an IPv4, a Steam id, or a 6-character relay code.
            if (d.Role == RoleJoin && !IsSteamId(d.HostIp) && !IsRelayCode(d.HostIp) && !RemoteIp(d.HostIp))
            {
                string ip = (d.HostIp ?? "").Trim();
                if (ip != "127.0.0.1")
                    return new ValidationError(DraftField.HostIp, "请输入 6 位中转码、Steam ID 或有效的 IPv4 地址。");
                if (!d.LocalPortMapping)
                    return new ValidationError(DraftField.HostIp, "127.0.0.1 是这台电脑自己。请填房主 IP，使用本机映射时须带端口。");
            }
            if (!ValidPort(d.Port)) return new ValidationError(DraftField.Port, "端口不对（1 到 65535）");
            // Empty room name is allowed (a default is generated). A non-empty one must
            // obey the same rule the lobby server enforces, or registration would fail.
            if (d.Role == RoleHost && !string.IsNullOrEmpty(d.RoomName)
                && !ValidRoomName(d.RoomName))
                return new ValidationError(DraftField.RoomName, "房间名最多 24 个字，且不能有换行等控制字符");
            return null;
        }

        /// <summary>
        /// Produce the exact mutations to apply to the Multiplayer section. Only Enabled,
        /// HostIp (guests), Port, PlayerName, and for hosts RoomName/LobbyEnabled are written.
        /// Dead keys (Password/SteamId) are gone: writing them made the config look richer
        /// than the code that reads it. LobbyUrl is left alone so a custom server survives.
        /// </summary>
        public static Dictionary<string, object> Mutations(Draft d)
        {
            var m = new Dictionary<string, object>();
            if (d == null) return m;
            m["Enabled"] = d.Role != RoleOff;
            // Persist the choice itself: Enabled alone cannot tell 开房 from 加入, so the
            // panel could not restore what the player picked last time.
            m["Role"] = d.Role;
            if (d.Role == RoleJoin) m["HostIp"] = d.HostIp.Trim();
            m["Port"] = d.Port;
            if (d.PlayerName != null) m["PlayerName"] = d.PlayerName.Trim();
            if (d.Role == RoleHost)
            {
                m["RoomName"] = (d.RoomName ?? "").Trim();
                m["LobbyEnabled"] = d.LobbyEnabled;
            }
            return m;
        }

        /// <summary>Human one-line summary for the panel footer.</summary>
        public static string Summary(Draft d)
        {
            if (d == null) return "";
            if (d.Role == RoleOff) return "单机：不开联机，正常玩。";
            // No hotkeys exist: the session opens by itself once a city is loaded.
            if (d.Role == RoleHost) return "开房：进图后自动开好房间。新游戏独立进度，读档继续原殖民地；改房名不重置进度。";
            return "加入：选房后自动连接并加载房主的城市；手动IP或Steam号先确认存档，无需自己选图。";
        }

        /// <summary>Where the panel writes. Same folder the mod already loads from.</summary>
        public static string ConfigPath(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot)) return "";
            return Path.Combine(gameRoot, "IFZ.ModPack", "modpack.json");
        }
    }
}
