using System;
using System.Collections.Generic;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Client-side visibility. Two pieces:
    /// 1. A pure-function battle board (plain text over rich-text uGUI, the same
    ///    technique every shipped overlay uses) so the shadow commander sees the
    ///    whole city: player squads, commanded bands, hordes, the HQ.
    /// 2. The multiplayer HUD line: peer name, latency, pact state, latest chat.
    /// The board is generated from NetDelta's interpolated positions - no new
    /// Unity APIs, fully testable offline, and nothing on screen uses internal ids.
    /// </summary>
    public static class NetView
    {
        public const int BoardCols = 44;
        public const int BoardRows = 16;
        public const float BoardSpanMeters = 1200f;    // world metres mapped edge to edge
        public const float ChatHoldSeconds = 10f;
        public const float HudRefreshInterval = 0.25f;
        public const float BoardRefreshInterval = 0.25f;

        private static string _chat = "";
        private static float _chatHold;
        private static bool _boardOpen;
        private static float _hudRefreshClock = HudRefreshInterval;
        private static float _boardRefreshClock;
        private static bool _boardRefreshPending;

        public static bool BoardOpen { get { return _boardOpen; } }

        // ----------------------------------------------------- battle board

        /// <summary>
        /// One rendered unit for the board. Positions come from NetDelta.TryRender.
        /// </summary>
        public struct Blip
        {
            public float X, Z;
            public byte Kind;      // 0 player squad, 1 commanded band, 2 horde
            public byte Count;
        }

        /// <summary>
        /// Draw the tactical board. HQ sits at the centre; cells beyond the span
        /// are clipped. Legend stays player-facing: no ids, no fractions enum.
        /// </summary>
        public static string BoardText(IList<Blip> blips, bool hasHq, float hqX, float hqZ,
                                       bool truce, float tide, float rttMs,
                                       IReadOnlyList<NetBases.Base> bases = null, string districtHint = "")
        {
            char[,] grid = new char[BoardRows, BoardCols];
            for (int r = 0; r < BoardRows; r++)
                for (int c = 0; c < BoardCols; c++)
                    grid[r, c] = ' ';

            // Other bases are one symbol, not five. The district used to be a second
            // alphabet on the same grid (F/O/W/M/D) that shared letters with nothing the
            // player could act on; the districts are spelled out in words below instead.
            if (bases != null)
                for (int i = 0; i < bases.Count; i++)
                {
                    NetBases.Base b = bases[i];
                    if (b == null || !b.Alive) continue;
                    Put(grid, b.X, b.Z, hqX, hqZ, '#');
                }

            for (int i = 0; i < blips.Count; i++)
            {
                Blip b = blips[i];
                char ch = b.Kind == 0 ? 'P' : b.Kind == 1 ? 'B' : 'Z';
                Put(grid, b.X, b.Z, hqX, hqZ, ch);
            }
            if (hasHq) Put(grid, hqX, hqZ, hqX, hqZ, 'H');

            StringBuilder sb = new StringBuilder();
            sb.Append("<b>战场态势</b>");
            sb.Append(truce ? " · <color=#9FE1CB>和平</color>" : " · <color=#E24B4A>交战</color>");
            // "x1.4" without a baseline reads like a score. It is a room dial that
            // starts at 1.0, and the host owns it.
            sb.Append(" · 尸潮压力 ").Append(tide.ToString("0.0")).Append(" 倍（开局 1.0）");
            if (rttMs >= 0f) sb.Append(" · 延迟 ").Append(rttMs.ToString("0")).Append("ms");
            sb.Append('\n');
            sb.Append("<mspace=0.6em>");
            for (int r = 0; r < BoardRows; r++)
            {
                for (int c = 0; c < BoardCols; c++) sb.Append(grid[r, c]);
                sb.Append('\n');
            }
            sb.Append("</mspace>");
            sb.Append("P 玩家小队 · B 被指挥小队 · Z 尸群 · H 你的基地 · # 别人的基地");
            string districts = DistrictWords(bases);
            if (districts.Length > 0)
                sb.Append("\n辖区 · ").Append(UiText.Cap(districts, 2, 12, 540f));
            if (!string.IsNullOrEmpty(districtHint))
                sb.Append("\n").Append(UiText.Cap(Escape(districtHint), 2, 12, 540f));
            if (_chatHold > 0f && _chat.Length > 0)
                sb.Append("\n<color=#E8C47A>房里说：")
                  .Append(UiText.Cap(Escape(_chat), 2, 12, 460f)).Append("</color>");
            return sb.ToString();
        }

        /// <summary>Who sits in which economy, in words: the letters are gone.</summary>
        private static string DistrictWords(IReadOnlyList<NetBases.Base> bases)
        {
            if (bases == null || bases.Count == 0) return "";
            string s = "";
            for (int i = 0; i < bases.Count; i++)
            {
                NetBases.Base b = bases[i];
                if (b == null || !b.Alive) continue;
                NetRegions.District d = NetRegions.ProfileFor(b.X, b.Z);
                if (d == null) continue;
                if (s.Length > 0) s += " · ";
                s += NetPeerRegistry.NameOf(b.Owner) + "=" + d.Name;
            }
            return s;
        }

        private static void Put(char[,] grid, float x, float z, float hqX, float hqZ, char ch)
        {
            float dx = x - hqX;
            float dz = z - hqZ;
            if (Math.Abs(dx) > BoardSpanMeters / 2f || Math.Abs(dz) > BoardSpanMeters / 2f) return;
            int col = BoardCols / 2 + (int)Math.Round(dx / BoardSpanMeters * BoardCols);
            int row = BoardRows / 2 - (int)Math.Round(dz / BoardSpanMeters * BoardRows);
            if (col < 0 || col >= BoardCols || row < 0 || row >= BoardRows) return;
            grid[row, col] = ch;
        }

        private static string Escape(string s)
        {
            return s == null ? "" : s.Replace("<", "＜").Replace(">", "＞");
        }

        // ------------------------------------------------------ HUD + chat

        /// <summary>The dedicated multiplayer HUD line (fourth line).</summary>
        public static string HudLine(bool active, string peer, float rttMs, bool truce)
        {
            return HudLine(active, peer, rttMs, truce, false, "");
        }

        /// <summary>
        /// One line that tells the player who they are, who they are with, and how the
        /// link is doing. The old line never said "you are the host" - a player could not
        /// tell which side they were on after alt-tabbing back in.
        /// </summary>
        public static string HudLine(bool active, string peer, float rttMs, bool truce,
                                     bool hosting, string bases)
        {
            if (!active) return "";
            // 房主没有对端可测：RttMs 在 link 为空时是 -1，旧代码一律写「连接中」，
            // 于是房主哪怕开局半小时也一直挂在「连接中」上——他根本没有正在建立的
            // 连接，只是在等第一个客人。玩家因此以为网络卡住了。
            string link = rttMs >= 0f ? rttMs.ToString("0") + "ms"
                        : hosting ? "等客人" : "连接中";
            string state = truce ? "和平" : "交战";
            string role = hosting ? "房主" : "客机";
            string head = "联机[" + role + "] " + peer;
            if (_chatHold > 0f && _chat.Length > 0)
                return head + " · " + state + " · 房里说：" + _chat;
            string body = head + " · " + state + " · 延迟 " + link;
            if (!string.IsNullOrEmpty(bases)) body += " · 基地 " + bases;
            // No trailing hotkey hint: every Alt binding was removed. The operations live
            // in the Esc → 联机 panel, and naming a dead key only teaches the wrong habit.
            return body;
        }

        public static void ShowChat(string line)
        {
            _chat = line ?? "";
            _chatHold = ChatHoldSeconds;
        }

        public static void Tick(float unscaledDt)
        {
            if (_chatHold > 0f) _chatHold -= unscaledDt;
        }

        public static void SetBoardOpen(bool open)
        {
            _boardOpen = open;
            _boardRefreshClock = 0f;
            _boardRefreshPending = open;
        }

        /// <summary>The tactical view is text; rebuilding it faster than 4 Hz only burns CPU.</summary>
        public static bool BoardRefreshDue(float unscaledDt)
        {
            if (!_boardOpen)
            {
                _boardRefreshClock = 0f;
                _boardRefreshPending = false;
                return false;
            }
            if (_boardRefreshPending)
            {
                _boardRefreshPending = false;
                return true;
            }
            if (unscaledDt > 0f) _boardRefreshClock += unscaledDt;
            if (_boardRefreshClock < BoardRefreshInterval - 0.0001f) return false;
            _boardRefreshClock = 0f;
            return true;
        }

        /// <summary>Throttle diagnostic HUD composition; it reads many live room layers.</summary>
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
            _boardOpen = false;
            _hudRefreshClock = HudRefreshInterval;
            _boardRefreshClock = 0f;
            _boardRefreshPending = false;
        }
    }
}
