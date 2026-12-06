using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// Room milestones.
    ///
    /// The campaign never congratulates you for surviving - it only ends when something
    /// goes wrong. Once the self-made 21-day victory was removed, a room had no reason to
    /// look past tonight, so every few days the whole room gets a supply drop.
    ///
    /// Deliberately small: enough to reward a streak, not enough to replace logistics.
    /// Front-loaded on purpose - day 3 lands while people are still learning the ropes,
    /// day 21 is for rooms that are already stable.
    /// </summary>
    public static class NetMilestone
    {
        public static readonly int[] Days = { 3, 7, 14, 21 };

        /// <summary>Resource/amount pairs handed to every seat, per milestone.</summary>
        private static readonly string[][] Rewards =
        {
            new[] { "res_food_rations", "40", "res_ammo", "25" },
            new[] { "res_wood", "60", "res_fuel", "25" },
            new[] { "res_food_rations", "60", "res_ammo", "40" },
            new[] { "res_food_rations", "50", "res_ammo", "50",
                    "res_wood", "50", "res_fuel", "50" }
        };

        private static int _reached;

        public static int Reached { get { return _reached; } }

        public static void Reset() { _reached = 0; }

        /// <summary>Next milestone day, or 0 when all of them are behind us.</summary>
        public static int NextDay
        {
            get { return _reached >= Days.Length ? 0 : Days[_reached]; }
        }

        /// <summary>
        /// 按天数推算应该已经过了几个。客人不发奖励，也就从不调用 Tick，
        /// 所以它的 _reached 永远是 0——直接用 _reached 显示会让客人一直看到
        /// 「里程碑：第 3 天」，哪怕房间已经到第 10 天了。
        /// </summary>
        public static int ReachedFor(int day)
        {
            int n = 0;
            for (int i = 0; i < Days.Length; i++) if (day >= Days[i]) n++;
            return n;
        }

        /// <summary>
        /// Host only. Returns the milestone days crossed since the last call, in order.
        /// A loaded save that jumps from day 2 to day 9 crosses two of them and both pay -
        /// silently skipping one would look like a bug to the room.
        ///
        /// Always returns a list, never null: the caller runs this every tick and a null
        /// return would turn "no milestone today" into a NullReferenceException.
        /// </summary>
        public static List<int> Tick(int day)
        {
            List<int> hit = new List<int>();
            while (_reached < Days.Length && day >= Days[_reached])
            {
                hit.Add(Days[_reached]);
                _reached++;
            }
            return hit;
        }

        /// <summary>Resource/amount pairs for one milestone day, or null for a non-milestone.</summary>
        public static string[] RewardFor(int day)
        {
            for (int i = 0; i < Days.Length; i++)
                if (Days[i] == day) return Rewards[i];
            return null;
        }

        public static void Pay(int day)
        {
            string[] pairs = RewardFor(day);
            if (pairs == null) return;
            NetCoop.QueueRewards("milestone:" + day, "第 " + day + " 天里程碑", NetPeerRegistry.ActiveOwners(), pairs);
            NetCoop.RetryRewards();
        }

        internal static void Pay(string[] pairs)
        {
            if (pairs == null || pairs.Length < 2) return;
            for (int i = 0; i < Rewards.Length; i++)
            {
                if (Rewards[i].Length != pairs.Length) continue;
                bool same = true; for (int p = 0; p < pairs.Length; p++) if (Rewards[i][p] != pairs[p]) same = false;
                if (same) { Pay(Days[i]); return; }
            }
            NetCoop.QueueRewards("milestone:custom:" + string.Join(":", pairs), "里程碑", NetPeerRegistry.ActiveOwners(), pairs);
            NetCoop.RetryRewards();
        }

        /// <summary>One line for the room page and the HUD; empty before the first day is known.</summary>
        public static string Line(int today)
        {
            // 取两者较大的：房主的 _reached 是权威（谁领过奖励），
            // 客人的 _reached 恒为 0，只能按天数推算。
            int done = _reached > ReachedFor(today) ? _reached : ReachedFor(today);
            if (done >= Days.Length) return "里程碑 全部达成";
            // 短句是硬要求：这一行和「全房任务」挤在同一个 540px 的容器里，
            // 加上「（还差 N 天）」会溢出两百多像素。
            return "里程碑 " + Days[done] + "天";
        }

        /// <summary>Plain-language copy for the event feed.</summary>
        public static string NoticeText(int day)
        {
            string[] reward = RewardFor(day);
            if (reward == null) return "撑过了第 " + day + " 天";
            string summary = NetCoop.RewardSummary("milestone:" + day);
            return "全房撑过第 " + day + " 天：" + (summary.Length > 0 ? summary : "补给待发")
                   + "（每份 " + DescribeReward(reward) + "）";
        }

        private static string DescribeReward(string[] pairs)
        {
            string s = "";
            for (int i = 0; i + 1 < pairs.Length; i += 2)
            {
                if (s.Length > 0) s += "、";
                s += NetRegions.Friendly(pairs[i]) + " " + pairs[i + 1];
            }
            return s;
        }

        // ------------------------------------------------------------ persistence

        public static int Export() { return _reached; }

        public static void Import(int reached)
        {
            _reached = reached < 0 ? 0 : (reached > Days.Length ? Days.Length : reached);
        }
    }
}
