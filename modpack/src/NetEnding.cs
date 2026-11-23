using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// A finish line for a room.
    ///
    /// The base game only knows failure states (HQ down, everyone dead, demo over) and the
    /// public multiplayer mods do not publish an ending at all. A co-op room that can only
    /// end by losing has no reason to keep going after day three, so this adds one shared
    /// objective: keep at least one base standing for GoalDays while the room finishes
    /// GoalOrders joint deliveries. Everyone wins or nobody does - individual score is kept
    /// for bragging rights, not as a separate victory condition.
    /// </summary>
    public static class NetEnding
    {
        public const int GoalDays = 21;
        public const int GoalOrders = 3;

        public sealed class State
        {
            /// <summary>0 running, 1 room won, 2 room lost.</summary>
            public byte Result;
            public int Day;
            public int Orders;
            public int Score;
            public string Reason = "";
        }

        private static State _state = new State();
        public static State Current { get { return _state; } }
        public static Action<State> OnEnd;

        public static bool Running { get { return _state.Result == 0; } }

        public static void Reset()
        {
            _state = new State();
        }

        public static string Line()
        {
            State s = _state;
            if (s.Result == 1) return "本局：全房胜利（第 " + s.Day + " 天）";
            if (s.Result == 2) return "本局：全房失守（第 " + s.Day + " 天）";
            return "本局目标：守 " + GoalDays + " 天 + 完成 " + GoalOrders
                   + " 轮联合订单（现 " + s.Day + "/" + GoalDays
                   + " 天，" + s.Orders + "/" + GoalOrders + " 单）";
        }

        public static string Summary()
        {
            State s = _state;
            string title = s.Result == 1 ? "全房胜利" : s.Result == 2 ? "全房失守" : "本局仍在进行";
            string best = NetWar.ScoreLine();
            return title + "\n\n守住了 " + s.Day + " 天 · 联合订单 "
                   + s.Orders + "/" + GoalOrders + "\n" + best
                   + "\n" + (string.IsNullOrEmpty(s.Reason) ? "" : s.Reason)
                   + "\n\nEsc → 联机 → 房间 → 再点一次「看结局」关闭本页";
        }

        /// <summary>Host only. Returns true when the room just ended.</summary>
        public static bool Tick(int day, int ordersCompleted)
        {
            if (!Running) return false;
            State s = _state;
            if (day > s.Day) s.Day = day;
            if (ordersCompleted > s.Orders) s.Orders = ordersCompleted;
            s.Score = NetWar.ScoreOf(NetPeerRegistry.Host == null
                ? "" : NetPeerRegistry.Host.Owner);

            if (NetBases.All.Count > 0 && NetBases.AliveCount == 0)
            {
                s.Result = 2;
                s.Reason = "所有基地都失守了。";
            }
            else if (s.Day >= GoalDays && s.Orders >= GoalOrders)
            {
                s.Result = 1;
                s.Reason = "房间守住了整座城。";
            }
            if (s.Result == 0) return false;
            Action<State> h = OnEnd;
            if (h != null)
            {
                try { h(s); } catch (Exception e) { ModPackLog.Warn("ending notice: " + e.Message); }
            }
            return true;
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
