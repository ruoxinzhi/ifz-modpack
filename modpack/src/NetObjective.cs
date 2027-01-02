using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// A shared goal that only a room can finish.
    ///
    /// Co-op needs a reason to act together that is not "the same wave is coming". Every
    /// three game days the room gets one delivery order - a resource and a number that no
    /// single seat can supply on its own in time. Everyone who pitches in gets paid when it
    /// lands, including the ones who only gave a little, because the point is the shared
    /// number going up, not a leaderboard.
    ///
    /// The alternative was a scripted event system, which would have meant new assets and
    /// new state the game does not know about. A pooled delivery order uses the purses and
    /// the clock that already exist, and it survives a save.
    /// </summary>
    public static class NetObjective
    {
        public const int CycleHours = 72;          // three game days
        public const float PerSeatGoal = 40f;      // goal grows with the room
        public const float Reward = 30f;

        public sealed class State
        {
            public int Id;
            public string Resource = "res_food_rations";
            public float Goal = 40f;
            public float Pool;
            public int StartHour;
            public int EndHour;
            public bool Done;
        }

        public sealed class SaveData
        {
            public State Current;
            public int Completed;
            public int LastHour = -1;
        }

        private static readonly string[] Rotation =
        {
            "res_food_rations", "res_ammo", "res_wood", "res_fuel"
        };

        private static State _current;
        private static int _lastHour = -1;

        public static Action<State> OnComplete;
        public static Action<string, float> OnContribute;

        public static State Current { get { return _current; } }
        public static int Completed { get; private set; }

        public static void Reset()
        {
            _current = null;
            _lastHour = -1;
            Completed = 0;
        }

        private static State Copy(State state)
        {
            return state == null ? null : new State
            {
                Id = state.Id, Resource = state.Resource, Goal = state.Goal, Pool = state.Pool,
                StartHour = state.StartHour, EndHour = state.EndHour, Done = state.Done
            };
        }

        public static SaveData Export()
        {
            return new SaveData { Current = Copy(_current), Completed = Completed, LastHour = _lastHour };
        }

        public static void Import(SaveData saved)
        {
            Reset();
            if (saved == null || saved.Completed < 0 || saved.LastHour < -1) return;
            State state = saved.Current;
            if (state != null && (state.Id < 0 || Array.IndexOf(Rotation, state.Resource) < 0
                || float.IsNaN(state.Goal) || float.IsInfinity(state.Goal) || state.Goal <= 0f
                || float.IsNaN(state.Pool) || float.IsInfinity(state.Pool)
                || state.Pool < 0f || state.Pool > state.Goal + 0.001f
                || state.StartHour < 0 || state.EndHour <= state.StartHour)) return;
            // Restoring a completed order must not run Complete or pay its rewards again.
            _current = Copy(state);
            Completed = saved.Completed;
            _lastHour = saved.LastHour;
        }

        public static float GoalFor(int seats)
        {
            int n = seats < 1 ? 1 : seats;
            return PerSeatGoal * n;
        }

        /// <summary>Start the next order. Deterministic in the cycle index.</summary>
        public static State Begin(int hour, int seats, int index)
        {
            NetCoop.TrimCompletedRewards("objective:");
            var s = new State
            {
                Id = index,
                Resource = Rotation[((index % Rotation.Length) + Rotation.Length) % Rotation.Length],
                Goal = GoalFor(seats),
                Pool = 0f,
                StartHour = hour,
                EndHour = hour + CycleHours
            };
            _current = s;
            return s;
        }

        /// <summary>
        /// Put supplies into the shared order. Returns null on success, or the reason it
        /// was refused. The goods leave the contributor's purse immediately.
        /// </summary>
        public static string Contribute(string owner, float amount)
        {
            if (_current == null) return "现在没有全房任务";
            if (_current.Done) return "这一单已经完成了";
            if (string.IsNullOrEmpty(owner)) return "没有座位";
            if (amount <= 0f) return "数量不对";
            float left = _current.Goal - _current.Pool;
            if (left <= 0f) return "这一单已经满了";
            if (amount > left) amount = left;
            if (!NetCoop.MoveExact(owner, null, _current.Resource, amount, delegate
            {
                _current.Pool += amount;
                if (_current.Pool + 0.001f >= _current.Goal) Complete();
            }))
                return "你的" + NetRegions.Friendly(_current.Resource) + "不够";

            Action<string, float> h = OnContribute;
            if (h != null)
            {
                try { h(owner, amount); } catch (Exception) { }
            }
            return null;
        }

        private static void Complete()
        {
            State s = _current;
            s.Done = true;
            Completed++;
            // Everyone seated gets paid, including whoever only gave a little: the order is
            // a room achievement, not a competition.
            List<string> owners = NetPeerRegistry.ActiveOwners();
            string payout = Rotation[(s.Id + 2) % Rotation.Length];
            NetCoop.QueueRewards(RewardKey(s), "全房任务", owners, new[] { payout, Reward.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            NetCoop.RetryRewards();
            ModPackLog.Info("joint order " + s.Id + " complete | " + NetCoop.RewardSummary(RewardKey(s)));
            Action<State> h = OnComplete;
            if (h != null)
            {
                try { h(s); } catch (Exception e) { ModPackLog.Warn("order notice: " + e.Message); }
            }
        }

        /// <summary>
        /// Drive the cycle from the game clock. A rewind (load) re-anchors instead of
        /// rolling a hundred cycles at once.
        /// </summary>
        public static int Tick(int hourKey, int seats)
        {
            if (hourKey < 0) { _lastHour = hourKey; return 0; }
            NetCoop.RetryRewards();
            if (_lastHour < 0)
            {
                _lastHour = hourKey;
                if (_current == null) Begin(hourKey, seats, 0);
                else if (hourKey >= _current.EndHour)
                {
                    // Loaded after the window closed: roll once, not once per missed hour.
                    Begin(hourKey, seats, _current.Id + 1);
                    return 1;
                }
                return 0;
            }
            if (hourKey < _lastHour) { _lastHour = hourKey; return 0; }      // F-008
            _lastHour = hourKey;
            if (_current == null)
            {
                Begin(hourKey, seats, 0);
                return 1;
            }
            if (hourKey < _current.EndHour) return 0;
            // The window closed. Whether it was met or missed, the next order starts now;
            // a missed order is not punished, it is simply replaced.
            Begin(hourKey, seats, _current.Id + 1);
            return 1;
        }

        /// <summary>
        /// Guest side: adopt the host's order verbatim. The host owns the clock and the
        /// pool; a guest only mirrors them. Without this the guest's Current stayed null,
        /// so 捐 computed "already full" and the button could never send anything.
        /// </summary>
        public static void ApplyRemote(int id, string resource, float goal, float pool,
                                       int startHour, int endHour, bool done)
        {
            // Id 0 is a real order (the first one). Only a negative id or a missing
            // resource means "no order" - rejecting id<=0 made the guest drop the very
            // first delivery for its whole 72-hour window.
            if (id < 0 || string.IsNullOrEmpty(resource)) { _current = null; return; }
            // The amounts arrive as raw floats and are shown and divided on this side, so
            // the bounds Import applies to a saved order decide whether this one is usable.
            if (float.IsNaN(goal) || float.IsInfinity(goal) || goal <= 0f
                || float.IsNaN(pool) || float.IsInfinity(pool)
                || pool < 0f || pool > goal + 0.001f) { _current = null; return; }
            State s = _current;
            if (s == null || s.Id != id)
            {
                s = new State();
                _current = s;
            }
            s.Id = id;
            s.Resource = resource;
            s.Goal = goal;
            s.Pool = pool;
            s.StartHour = startHour;
            s.EndHour = endHour;
            s.Done = done;
        }

        public static string Line()
        {
            State s = _current;
            // 「全房任务」这个名字要能直接读出该做什么，玩家读不出要做什么。说成「全房任务 + 差多少」，
            // 一眼就知道该往公共箱里放东西。
            if (s == null) return "全房任务：等开局";
            if (s.Done)
            {
                string summary = NetCoop.RewardSummary(RewardKey(s));
                return "全房任务：已完成" + (summary.Length > 0 ? "，" + summary : "");
            }
            return "全房任务：凑 " + NetRegions.Friendly(s.Resource) + " "
                   + s.Pool.ToString("0") + "/" + s.Goal.ToString("0");
        }

        private static string RewardKey(State state) { return "objective:" + state.Id + ":" + state.StartHour; }
        public static string CompletionDetail(State state)
        { return NetRegions.Friendly(state.Resource) + "，" + NetCoop.RewardSummary(RewardKey(state)); }
        public static string CompletionNotice(State state)
        { return "全房任务完成：" + CompletionDetail(state); }

        /// <summary>Progress 0..1, for a bar or a colour.</summary>
        public static float Progress
        {
            get
            {
                if (_current == null || _current.Goal <= 0f) return 0f;
                float p = _current.Pool / _current.Goal;
                return p < 0f ? 0f : (p > 1f ? 1f : p);
            }
        }
    }
}
