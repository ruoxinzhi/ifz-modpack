using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;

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
        private const string HarmonyId = "ifz.modpack.report";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static string _remoteRanking;
        private static bool _remote;
        private static int _remoteRevision, _revision, _publishedRevision;
        private static float _reportClock;
        private static byte[] _reportContent;
        private static NetMessage _report;
        public static State Current { get { return _state; } }

        public static bool Running { get { return _state.Result == 0; } }

        public static void Reset()
        {
            _state = new State();
            ResetTransport();
        }

        public static void ResetTransport()
        {
            NetSummaryView.ResetBindings();
            if (_remote) _state = new State();
            _remote = false; _remoteRanking = null;
            _remoteRevision = _revision = _publishedRevision = 0;
            _reportClock = 0f; _reportContent = null; _report = null;
        }

        public static void Install()
        {
            Uninstall();
            NetSummaryView.Install();
            Type type = ReflectionUtil.FindType("Controllers.GameOverController");
            if (type == null) return;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            MethodInfo ended = type.GetMethod("PlayEndgameSequence", flags);
            MethodInfo cleared = type.GetMethod("ShowZoneClearedPanel", flags);
            if (ended != null) Harmony.Patch(ended, new HarmonyMethod(typeof(NetEnding).GetMethod("NativeEndingPrefix")),
                new HarmonyMethod(typeof(NetEnding).GetMethod("NativeEndedPostfix")));
            if (cleared != null) Harmony.Patch(cleared, null, new HarmonyMethod(typeof(NetEnding).GetMethod("ZoneClearedPostfix")));
        }

        public static void Uninstall()
        {
            Harmony.UnpatchAll(HarmonyId);
            NetSummaryView.RemoveAll();
        }

        public static void NativeEndingPrefix(object __instance, out bool __state)
        {
            __state = !object.Equals(GameBridge.Member(__instance, "IsGameOver"), false);
        }

        public static void NativeEndedPostfix(object __instance, object __0, bool __state)
        {
            if (__state || !object.Equals(GameBridge.Member(__instance, "IsGameOver"), true)) return;
            string reason = __0 == null ? "" : __0.ToString();
            switch (reason)
            {
                case "AllDead": reason = "居民全部死亡"; break;
                case "HqFallen": case "HqRaided": reason = "最后一座总部失守"; break;
                case "EndOfPreAlpha": reason = "当前版本内容结束"; break;
                case "AllInfected": reason = "居民全部感染"; break;
                case "Hunger": reason = "饥饿"; break;
                case "Assassination": reason = "指挥官遭到暗杀"; break;
                case "ZoneCleared": reason = "区域已清空"; break;
            }
            RecordNativeEnding(reason);
        }

        public static void ZoneClearedPostfix()
        {
            RecordNativeEnding("区域已清空");
        }

        private static void RecordNativeEnding(string reason)
        {
            if (!NetPatches.Hosting || _state.Result == 2) return;
            Track(GameBridge.Day, NetObjective.Completed);
            _state.Result = 2; _state.Reason = reason;
            NetMessage report = Report();
            _publishedRevision = _revision;
            NetRoom.Broadcast(report);
            NetSummaryView.ReportReady();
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
            string best = _remote ? _remoteRanking ?? "战功：等待房主同步" : NetWar.ScoreLine();
            return title + "\n\n第 " + s.Day + " 天 · 全房任务 " + s.Orders + " 单\n" + best
                   + "\n" + (string.IsNullOrEmpty(s.Reason) ? "" : s.Reason)
                   + "\n\n结局由游戏自己判定；这里只记战绩。点击「知道了」关闭本页";
        }

        /// <summary>
        /// Host only. Records the running tally. It never ends the room: the base game
        /// decides that (HQ lost / all dead / hunger), and the multi-base layer widens
        /// "HQ lost" to "no base left" elsewhere.
        /// </summary>
        public static void Track(int day, int ordersCompleted)
        {
            State s = _state;
            if (s.Result == 2) return;
            if (day > s.Day) s.Day = day;
            if (ordersCompleted > s.Orders) s.Orders = ordersCompleted;
            s.Score = NetWar.ScoreOf(NetPeerRegistry.Host == null
                ? "" : NetPeerRegistry.Host.Owner);
        }

        // -------------------------------------------------------------- wire

        /// <summary>Complete authoritative state for the baseline and changed report updates.</summary>
        public static NetMessage Report()
        {
            string ranking = NetWar.ScoreLine();
            Validate(_state, ranking);
            byte[] content = new NetWriter().U8(_state.Result).I32(_state.Day)
                .I32(_state.Orders).I32(_state.Score).Text(_state.Reason ?? "").Text(ranking).Build();
            bool changed = _reportContent == null || content.Length != _reportContent.Length;
            for (int i = 0; !changed && i < content.Length; i++) changed = content[i] != _reportContent[i];
            if (changed)
            {
                if (_revision == int.MaxValue) throw new InvalidOperationException("report revision exhausted");
                _revision++;
                _reportContent = content;
                _report = new NetMessage(NetMsg.ReportState, new NetWriter().U8(1).I32(_revision)
                    .U8(_state.Result).I32(_state.Day).I32(_state.Orders).I32(_state.Score)
                    .Text(_state.Reason ?? "").Text(ranking).Build());
            }
            // The first baseline also establishes the unchanged-state publication baseline.
            // Later joining peers must not swallow a change still owed to earlier peers.
            if (_publishedRevision == 0) _publishedRevision = _revision;
            return _report;
        }

        public static NetMessage PollReport(float dt)
        {
            if (dt <= 0f || float.IsNaN(dt) || float.IsInfinity(dt)) return null;
            _reportClock += dt;
            if (_reportClock < 1f) return null;
            _reportClock = 0f;
            NetMessage report = Report();
            if (_publishedRevision == _revision) return null;
            _publishedRevision = _revision;
            return report;
        }

        public static void ApplyReport(NetMessage msg)
        {
            if (msg == null || msg.Type != NetMsg.ReportState) return;
            var r = new NetReader(msg.Payload);
            if (r.U8() != 1) throw new InvalidDataException("unsupported report state");
            int revision = r.I32();
            var state = new State { Result = r.U8(), Day = r.I32(), Orders = r.I32(), Score = r.I32(), Reason = r.Text() };
            string ranking = r.Text();
            Validate(state, ranking);
            if (revision <= 0 || r.HasMore()) throw new InvalidDataException("invalid report state");
            if (revision <= _remoteRevision) return;
            _state = state; _remoteRanking = ranking; _remoteRevision = revision; _remote = true;
            NetSummaryView.ReportReady();
        }

        private static void Validate(State state, string ranking)
        {
            if (state.Result > 2 || state.Day < 0 || state.Orders < 0 || state.Score < 0
                || (state.Reason != null && state.Reason.Length > 512)
                || ranking == null || ranking.Length > 2048)
                throw new InvalidDataException("invalid report values");
        }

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
            if (msg == null || msg.Type != NetMsg.Ending) return;
            _state = Decode(msg.Payload);
            _remote = true;
            NetSummaryView.ReportReady();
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
            Reset();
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
