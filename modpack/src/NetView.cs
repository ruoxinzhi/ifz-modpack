using System;
using System.Globalization;

namespace IFZ.ModPack
{
    /// <summary>Connection and recent chat text appended to the native clock tooltip.</summary>
    public static class NetView
    {
        public const float ChatHoldSeconds = 10f;
        public const float HudRefreshInterval = 0.25f;
        private static string _chat = "";
        private static float _chatHold;
        private static float _hudRefreshClock = HudRefreshInterval;

        public static string HudLine(bool active, string peer, float rttMs, bool truce)
        {
            return HudLine(active, peer, rttMs, truce, false, "");
        }

        public static string HudLine(bool active, string peer, float rttMs, bool truce,
                                     bool hosting, string bases)
        {
            if (!active) return "";
            string name = UiText.Clip(SingleLine(peer), 10f);
            string link = HasRtt(rttMs) ? "延迟 " + Rtt(rttMs)
                : hosting && name.Length == 0 ? "等待客人" : "延迟待测";
            string body = "联机[" + (hosting ? "房主" : "客机") + "] · " + link + " · " + (truce ? "和平" : "交战");
            if (name.Length > 0) body += " · " + name;
            if (!string.IsNullOrWhiteSpace(bases)) body += " · 基地 " + SingleLine(bases);
            if (_chatHold > 0f && _chat.Length > 0) body += " · 房里说：" + _chat;
            return body;
        }

        public static string HudLine(bool active, string peer, float rttMs, bool truce,
                                     bool hosting, string bases, string transport, string candidate)
        {
            if (!active) return "";
            string name = UiText.Clip(SingleLine(peer), 10f);
            string route = RouteLabel(transport, candidate);
            string link = HasRtt(rttMs)
                ? route + " · " + Rtt(rttMs)
                : hosting && name.Length == 0 ? "等待客人" : route + " · 延迟待测";
            string body = "联机[" + (hosting ? "房主" : "客机") + "] · " + link + " · " + (truce ? "和平" : "交战");
            if (name.Length > 0) body += " · " + name;
            if (!string.IsNullOrWhiteSpace(bases)) body += " · 基地 " + SingleLine(bases);
            if (_chatHold > 0f && _chat.Length > 0) body += " · 房里说：" + _chat;
            return body;
        }

        public static string RouteLabel(string transport, string candidate)
        {
            string kind = SingleLine(transport).ToLowerInvariant();
            string path = SingleLine(candidate).ToLowerInvariant();
            if (kind == "webrtc-relay") return "Cloudflare 中转";
            if (kind == "webrtc-p2p")
            {
                if (path == "srflx" || path == "prflx") return "P2P 打洞";
                return "P2P 直连";
            }
            if (path == "steam") return "Steam P2P";
            if (path == "relay") return "服务器中转";
            if (kind == "tcp") return "TCP 直连";
            return "联机";
        }

        private static bool HasRtt(float rttMs) { return !float.IsNaN(rttMs) && !float.IsInfinity(rttMs) && rttMs >= 0f; }
        private static string Rtt(float rttMs) { return rttMs.ToString("0", CultureInfo.InvariantCulture) + " ms"; }
        private static string SingleLine(string value)
        { return (value ?? "").Replace('<', '＜').Replace('>', '＞').Replace('\r', ' ').Replace('\n', ' ').Trim(); }

        public static void ShowChat(string line)
        {
            _chat = SingleLine(line);
            _chatHold = ChatHoldSeconds;
            if (_chat.Length > 0)
            {
                NetMenus.ReceiveMessage("房间聊天", _chat, "chat", "");
                NativeMessageEntry.ShowNotice("房间聊天", _chat);
            }
        }

        public static void Tick(float unscaledDt)
        {
            if (_chatHold > 0f) _chatHold -= unscaledDt;
        }

        public static bool HudRefreshDue(float unscaledDt)
        {
            if (unscaledDt > 0f) _hudRefreshClock += unscaledDt;
            if (_hudRefreshClock < HudRefreshInterval) return false;
            _hudRefreshClock = 0f;
            return true;
        }

        public static void Reset()
        {
            _chat = "";
            _chatHold = 0f;
            _hudRefreshClock = HudRefreshInterval;
        }
    }
}
