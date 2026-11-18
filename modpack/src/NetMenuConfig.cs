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
    /// The GUI writes the same IFZ.ModPack/modpack.json the wizard writes, then calls
    /// ModPack.Reload() so the change takes effect without restarting the game.
    /// </summary>
    public static class NetMenuConfig
    {
        public const string RoleHost = "host";
        public const string RoleJoin = "join";
        public const string RoleOff = "off";

        /// <summary>What the panel collects: role, guest's host IP, port, player name.</summary>
        public sealed class Draft
        {
            // Host is the common case and matches the 开始联机 action. Defaulting to Off
            // while the action silently forced Host made the panel lie about the outcome.
            public string Role = RoleHost;
            public string HostIp = "127.0.0.1";
            public int Port = 7777;
            public string PlayerName = "";
            /// <summary>Empty = open room.</summary>
            public string Password = "";
            /// <summary>Host's Steam id. Present = join over Steam P2P, no port forwarding.</summary>
            public string SteamId = "";
        }

        /// <summary>SteamID64 as printed by Steam: 17 digits, nothing else.</summary>
        public static bool ValidSteamId(string text)
        {
            string t = (text ?? "").Trim();
            if (t.Length < 15 || t.Length > 20) return false;
            for (int i = 0; i < t.Length; i++)
                if (t[i] < '0' || t[i] > '9') return false;
            return true;
        }

        /// <summary>Validate four IPv4 octets, each 0..255. No DNS, no ranges.</summary>
        public static bool ValidIp(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string[] parts = text.Trim().Split('.');
            if (parts.Length != 4) return false;
            for (int i = 0; i < 4; i++)
            {
                string p = parts[i];
                if (p.Length == 0 || p.Length > 3) return false;
                int v;
                if (!int.TryParse(p, out v)) return false;
                if (v < 0 || v > 255) return false;
            }
            return true;
        }

        public static bool ValidPort(int port) { return port >= 1 && port <= 65535; }

        /// <summary>
        /// A draft is committable when the role is chosen and, for a guest, the IP is valid.
        /// Host/off need no IP (a host uses whatever the field says but it is irrelevant).
        /// </summary>
        public static string Refusal(Draft d)
        {
            if (d == null) return "没有配置";
            if (d.Role != RoleHost && d.Role != RoleJoin && d.Role != RoleOff) return "没选模式";
            if (d.Role == RoleJoin)
            {
                // A Steam id makes the IP irrelevant: Steam routes the packets.
                bool bySteam = !string.IsNullOrEmpty((d.SteamId ?? "").Trim());
                if (bySteam)
                {
                    if (!ValidSteamId(d.SteamId)) return "Steam 号不对（17 位数字，个人资料里能看到）";
                }
                else if (!ValidIp(d.HostIp))
                    return "房主地址不对（填 IP，或填房主的 Steam 号）";
            }
            if (!ValidPort(d.Port)) return "端口不对（1 到 65535）";
            return null;
        }

        /// <summary>
        /// Produce the exact mutations to apply to the Multiplayer section. Only Enabled,
        /// HostIp, Port and PlayerName are touched; every other field is left as-is by the
        /// shell. Returned dictionary holds the keys to write.
        /// </summary>
        public static Dictionary<string, object> Mutations(Draft d)
        {
            var m = new Dictionary<string, object>();
            if (d == null) return m;
            m["Enabled"] = d.Role != RoleOff;
            if (d.Role == RoleJoin) m["HostIp"] = d.HostIp.Trim();
            m["Port"] = d.Port;
            m["Password"] = (d.Password ?? "").Trim();
            m["SteamId"] = (d.SteamId ?? "").Trim();
            if (d.PlayerName != null) m["PlayerName"] = d.PlayerName.Trim();
            return m;
        }

        /// <summary>Human one-line summary for the panel footer.</summary>
        public static string Summary(Draft d)
        {
            if (d == null) return "";
            if (d.Role == RoleOff) return "单机模式：联机已关闭";
            // No hotkeys exist: the session opens by itself once a city is loaded.
            if (d.Role == RoleHost) return "开房模式：等朋友连入，进游戏后自动开好房间";
            return "加入模式：连到 " + d.HostIp + ":" + d.Port + "，进游戏后自动连上";
        }

        /// <summary>Where the panel writes. Same folder the mod already loads from.</summary>
        public static string ConfigPath(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot)) return "";
            return Path.Combine(gameRoot, "IFZ.ModPack", "modpack.json");
        }
    }
}
