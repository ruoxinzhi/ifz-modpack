using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Presentation data for the native room and clock panels.
    /// </summary>
    public static class NetView
    {
        public const int BoardCols = 27;
        public const int BoardRows = 13;
        public const float BoardSpanMeters = 1200f;
        internal const float MapTextWidth = 430f;
        internal const int MapFontSize = 14;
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

        public sealed class TacticalBoard
        {
            internal TacticalBoard(string header, string map, string legend, string summary, string footer)
            {
                Header = header; Map = map; Legend = legend; Summary = summary; Footer = footer;
            }

            public string Header { get; }
            public string Map { get; }
            public string Legend { get; }
            public string Summary { get; }
            public string Footer { get; }

            public override string ToString()
            {
                return Header + "\n" + Map + "\n" + Legend + "\n" + Summary
                    + (Footer.Length == 0 ? "" : "\n" + Footer);
            }
        }

        [Flags]
        private enum Mark : byte { Empty = 0, Player = 1, Band = 2, Horde = 4, Base = 8, Home = 16 }

        private struct Cell
        {
            public Mark Marks;
            public int Contacts;
        }

        private struct Anchor
        {
            public bool Found;
            public double X, Z;
            private double _distance;

            public void Consider(float x, float z, double centerX, double centerZ)
            {
                double dx = x - centerX, dz = z - centerZ;
                double distance = dx * dx + dz * dz;
                if (Found && (distance > _distance || (distance == _distance && (x > X || (x == X && z >= Z)))))
                    return;
                Found = true; X = x; Z = z; _distance = distance;
            }
        }

        public static string BoardText(IList<Blip> blips, bool hasHq, float hqX, float hqZ,
                                       bool truce, float tide, float rttMs,
                                       IReadOnlyList<NetBases.Base> bases = null, string districtHint = "")
        {
            return BuildBoard(blips, hasHq, hqX, hqZ, truce, tide, rttMs, bases, districtHint).ToString();
        }

        public static TacticalBoard BuildBoard(IList<Blip> blips, bool hasHq, float hqX, float hqZ,
                                               bool truce, float tide, float rttMs,
                                               IReadOnlyList<NetBases.Base> bases = null, string districtHint = "",
                                               string localOwner = "")
        {
            hasHq &= IsFinite(hqX) && IsFinite(hqZ);
            var grid = new Cell[BoardRows * BoardCols];
            int valid = 0, outside = 0, overlaps = 0;
            double centerX = hqX, centerZ = hqZ;
            if (!hasHq)
            {
                double minX = double.PositiveInfinity, minZ = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxZ = double.NegativeInfinity;
                if (bases != null)
                    for (int i = 0; i < bases.Count; i++)
                    {
                        NetBases.Base b = bases[i];
                        if (ValidBase(b)) ExpandBounds(b.X, b.Z, ref minX, ref minZ, ref maxX, ref maxZ);
                    }
                if (blips != null)
                    for (int i = 0; i < blips.Count; i++)
                    {
                        Blip b = blips[i];
                        if (ValidBlip(b)) ExpandBounds(b.X, b.Z, ref minX, ref minZ, ref maxX, ref maxZ);
                    }
                centerX = double.IsPositiveInfinity(minX) ? 0d : (minX + maxX) * 0.5d;
                centerZ = double.IsPositiveInfinity(minZ) ? 0d : (minZ + maxZ) * 0.5d;
                if (maxX - minX > BoardSpanMeters || maxZ - minZ > BoardSpanMeters)
                {
                    var anchor = new Anchor();
                    if (bases != null)
                        for (int i = 0; i < bases.Count; i++)
                        {
                            NetBases.Base b = bases[i];
                            if (ValidBase(b)) anchor.Consider(b.X, b.Z, centerX, centerZ);
                        }
                    if (!anchor.Found && blips != null)
                        for (int i = 0; i < blips.Count; i++)
                        {
                            Blip b = blips[i];
                            if (ValidBlip(b)) anchor.Consider(b.X, b.Z, centerX, centerZ);
                        }
                    if (anchor.Found) { centerX = anchor.X; centerZ = anchor.Z; }
                }
            }

            if (hasHq) Put(grid, hqX, hqZ, centerX, centerZ, Mark.Home, ref valid, ref outside);
            if (bases != null)
                for (int i = 0; i < bases.Count; i++)
                {
                    NetBases.Base b = bases[i];
                    if (!ValidBase(b)) continue;
                    if (hasHq && (!string.IsNullOrEmpty(localOwner) ? localOwner == b.Owner : b.X == hqX && b.Z == hqZ))
                        continue; // The replicated HQ is already painted above.
                    Put(grid, b.X, b.Z, centerX, centerZ, Mark.Base, ref valid, ref outside);
                }
            if (blips != null)
                for (int i = 0; i < blips.Count; i++)
                {
                    Blip b = blips[i];
                    if (!ValidBlip(b)) continue;
                    Mark mark = b.Kind == 0 ? Mark.Player : b.Kind == 1 ? Mark.Band : Mark.Horde;
                    Put(grid, b.X, b.Z, centerX, centerZ, mark, ref valid, ref outside);
                }

            string header = "<b>战场态势</b>  ·  " + (truce ? "<color=#9FE1CB>和平</color>" : "<color=#F69288>交战</color>")
                + "  ·  尸潮压力 " + (IsFinite(tide) && tide >= 0f ? tide.ToString("0.0", CultureInfo.InvariantCulture) + " 倍" : "未同步")
                + (HasRtt(rttMs) ? "  ·  延迟 " + Rtt(rttMs) : "");
            var map = new StringBuilder(640);
            map.Append("<mspace=0.6em><color=#8998A0>+").Append('-', BoardCols).Append("+</color>\n");
            for (int r = 0; r < BoardRows; r++)
            {
                map.Append("<color=#8998A0>|</color>");
                for (int c = 0; c < BoardCols; c++)
                {
                    Cell cell = grid[r * BoardCols + c];
                    if (cell.Contacts > 1) overlaps++;
                    map.Append(Glyph(cell.Marks));
                }
                map.Append("<color=#8998A0>|</color>\n");
            }
            map.Append("<color=#8998A0>+").Append('-', BoardCols).Append("+</color></mspace>");
            string legend = Glyph(Mark.Home) + " 你的总部\n" + Glyph(Mark.Base) + " 其他总部\n"
                + Glyph(Mark.Player) + " 玩家小队\n" + Glyph(Mark.Band) + " 受指挥小队\n"
                + Glyph(Mark.Horde) + " 尸群\n" + Glyph(Mark.Player | Mark.Horde) + " 多类目标重叠";
            string summary = valid == 0 ? "还没有收到战场态势" :
                (hasHq ? "以你的总部为中心" : "尚未选定总部 · 按目标定位") +
                "\n北 ↑  ·  东 →  ·  1.2 公里见方\n图内 " + (valid - outside) + "  ·  重叠 " + overlaps + "  ·  范围外 " + outside;
            var footer = new StringBuilder();
            string districts = DistrictWords(bases);
            if (districts.Length > 0) AppendFooter(footer, "辖区 · " + districts);
            if (!string.IsNullOrWhiteSpace(districtHint)) AppendFooter(footer, SingleLine(districtHint));
            if (_chatHold > 0f && _chat.Length > 0) AppendFooter(footer, "房里说：" + _chat);
            return new TacticalBoard(header, map.ToString(), legend, summary, footer.ToString());
        }

        private static string Glyph(Mark mark)
        {
            if ((mark & Mark.Home) != 0) return "<color=#9FE1CB>H</color>";
            switch (mark)
            {
                case Mark.Empty: return " ";
                case Mark.Player: return "<color=#A8D8F5>P</color>";
                case Mark.Band: return "<color=#E8C47A>B</color>";
                case Mark.Horde: return "<color=#F69288>Z</color>";
                case Mark.Base: return "<color=#CBD2DB>#</color>";
                default: return "<color=#FFE4A7>!</color>";
            }
        }

        private static void AppendFooter(StringBuilder footer, string line)
        {
            if (line.Length == 0) return;
            if (footer.Length > 0) footer.Append('\n');
            footer.Append(line);
        }

        private static string DistrictWords(IReadOnlyList<NetBases.Base> bases)
        {
            if (bases == null || bases.Count == 0) return "";
            // This is a point-in-time roster snapshot. Names may be mutated in place or
            // replaced when a room changes, so a cross-refresh cache would go stale.
            IReadOnlyList<NetPeer> peers = NetPeerRegistry.Peers;
            var peersByOwner = new Dictionary<string, NetPeer>(StringComparer.Ordinal);
            for (int i = 0; i < peers.Count; i++)
            {
                NetPeer peer = peers[i];
                if (peer != null && !string.IsNullOrEmpty(peer.Owner) && !peersByOwner.ContainsKey(peer.Owner))
                    peersByOwner.Add(peer.Owner, peer);
            }
            var s = new StringBuilder();
            for (int i = 0; i < bases.Count; i++)
            {
                NetBases.Base b = bases[i];
                if (!ValidBase(b)) continue;
                NetRegions.District d = NetRegions.ProfileFor(b.X, b.Z);
                if (d == null) continue;
                if (s.Length > 0) s.Append(" · ");
                NetPeer peer;
                peersByOwner.TryGetValue(b.Owner ?? "", out peer);
                s.Append(SingleLine(NetPeerRegistry.DisplayNameOf(b.Owner, peer))).Append("=").Append(d.Name);
            }
            return s.ToString();
        }

        private static bool ValidBase(NetBases.Base b) { return b != null && b.Alive && IsFinite(b.X) && IsFinite(b.Z); }
        private static bool ValidBlip(Blip b) { return b.Kind <= 2 && IsFinite(b.X) && IsFinite(b.Z); }
        private static bool IsFinite(float n) { return !float.IsNaN(n) && !float.IsInfinity(n); }

        private static void ExpandBounds(float x, float z, ref double minX, ref double minZ, ref double maxX, ref double maxZ)
        {
            minX = Math.Min(minX, x); minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x); maxZ = Math.Max(maxZ, z);
        }

        private static void Put(Cell[] grid, float x, float z, double centerX, double centerZ, Mark mark,
                                ref int valid, ref int outside)
        {
            valid++;
            double dx = x - centerX;
            double dz = z - centerZ;
            const float radius = BoardSpanMeters / 2f;
            if (Math.Abs(dx) > radius || Math.Abs(dz) > radius) { outside++; return; }
            int col = (int)Math.Round((dx + radius) / BoardSpanMeters * (BoardCols - 1));
            int row = (int)Math.Round((radius - dz) / BoardSpanMeters * (BoardRows - 1));
            ref Cell cell = ref grid[row * BoardCols + col];
            cell.Marks |= mark;
            cell.Contacts++;
        }

        private static string SingleLine(string s)
        {
            return (s ?? "").Replace('<', '＜').Replace('>', '＞').Replace('\r', ' ').Replace('\n', ' ').Trim();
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
            string name = UiText.Clip(SingleLine(peer), 10f);
            string link = HasRtt(rttMs) ? "延迟 " + Rtt(rttMs)
                : hosting && name.Length == 0 ? "等待客人" : "延迟待测";
            string body = "联机[" + (hosting ? "房主" : "客机") + "] · " + link + " · " + (truce ? "和平" : "交战");
            if (name.Length > 0) body += " · " + name;
            if (!string.IsNullOrWhiteSpace(bases)) body += " · 基地 " + SingleLine(bases);
            if (_chatHold > 0f && _chat.Length > 0) body += " · 房里说：" + _chat;
            return body;
        }

        private static bool HasRtt(float rttMs) { return IsFinite(rttMs) && rttMs >= 0f; }
        private static string Rtt(float rttMs) { return rttMs.ToString("0", CultureInfo.InvariantCulture) + " ms"; }

        public static void ShowChat(string line)
        {
            _chat = SingleLine(line);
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
