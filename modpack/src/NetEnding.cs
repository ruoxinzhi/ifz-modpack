using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Per-run scoreboard for a co-op room.
    ///
    /// The room ends the way the base game ends it: HQ lost, everyone dead, hunger, or a
    /// zone cleared. `NetBasesPatches.HandleHqFallenPrefix` already widens "HQ lost" to
    /// "the last base is gone", so nothing here decides a winner - the game does. This
    /// type only keeps the running tally (day, joint orders, score) so the board can show
    /// what the room did after it is over, and so a reload does not lose it.
    /// </summary>
    public static class NetEnding
    {
        public sealed class State
        {
            /// <summary>0 running, 2 ended. Kept for save compatibility; 1 is retired.</summary>
            public byte Result;
            public int Day;
            public int Orders;
            public int Score;
            public string Reason = "";
        }

        private static State _state = new State();
        public static State Current { get { return _state; } }

        public static bool Running { get { return _state.Result == 0; } }

        public static void Reset()
        {
            _state = new State();
        }

        /// <summary>One line for the room page and the HUD: what the room has done so far.</summary>
        public static string Line()
        {
            State s = _state;
            if (s.Result == 2) return "本局已结束（第 " + s.Day + " 天）";
            return "第 " + s.Day + " 天 · 全房任务 " + s.Orders + " 单";
        }

        public static string Summary()
        {
            State s = _state;
            string title = s.Result == 2 ? "本局已结束" : "本局战报";
            string best = NetWar.ScoreLine();
            return title + "\n\n第 " + s.Day + " 天 · 全房任务 " + s.Orders + " 单\n" + best
                   + "\n" + (string.IsNullOrEmpty(s.Reason) ? "" : s.Reason)
                   + "\n\n结局由游戏自己判定；这里只记战绩。再点一次「战报」关闭本页";
        }

        /// <summary>
        /// Host only. Records the running tally. It never ends the room: the base game
        /// decides that (HQ lost / all dead / hunger), and the multi-base layer widens
        /// "HQ lost" to "no base left" elsewhere.
        /// </summary>
        public static void Track(int day, int ordersCompleted)
        {
            State s = _state;
            if (day > s.Day) s.Day = day;
            if (ordersCompleted > s.Orders) s.Orders = ordersCompleted;
            s.Score = NetWar.ScoreOf(NetPeerRegistry.Host == null
                ? "" : NetPeerRegistry.Host.Owner);
        }

        // -------------------------------------------------------------- wire

        public static NetMessage Encode(State s)
        {
            return new NetMessage(NetMsg.Ending, new NetWriter()
                .U8(s.Result).I32(s.Day).I32(s.Orders).I32(s.Score).Text(s.Reason ?? "").Build());
        }

        public static State Decode(byte[] payload)
        {
            NetReader r = new NetReader(payload);
            var s = new State
            {
                Result = r.U8(),
                Day = r.I32(),
                Orders = r.I32(),
                Score = r.I32()
            };
            try { s.Reason = r.Text(); } catch (Exception) { }
            return s;
        }

        public static void Apply(NetMessage msg)
        {
            if (msg == null) return;
            _state = Decode(msg.Payload);
        }

        // ---------------------------------------------------------- persistence

        public sealed class Paper
        {
            public byte Result;
            public int Day, Orders, Score;
            public string Reason;
        }

        public static Paper Export()
        {
            return new Paper
            {
                Result = _state.Result, Day = _state.Day, Orders = _state.Orders,
                Score = _state.Score, Reason = _state.Reason
            };
        }

        public static void Import(Paper p)
        {
            _state = p == null ? new State() : new State
            {
                Result = p.Result, Day = p.Day, Orders = p.Orders,
                Score = p.Score, Reason = p.Reason ?? ""
            };
        }

        public static void Save(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "ending.json"),
                    Newtonsoft.Json.JsonConvert.SerializeObject(Export(),
                        Newtonsoft.Json.Formatting.Indented), Encoding.UTF8);
            }
            catch (Exception e) { ModPackLog.Warn("ending save: " + e.Message); }
        }

        public static void Load(string directory)
        {
            try
            {
                string path = Path.Combine(directory ?? "", "ending.json");
                if (!File.Exists(path)) return;
                Import(Newtonsoft.Json.JsonConvert.DeserializeObject<Paper>(
                    File.ReadAllText(path, Encoding.UTF8)));
            }
            catch (Exception e) { ModPackLog.Warn("ending load: " + e.Message); }
        }
    }
}
