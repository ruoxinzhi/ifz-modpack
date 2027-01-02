using System;

namespace IFZ.ModPack
{
    public enum ContractKind { None = 0, StoreFood = 1, StoreAmmo = 2, StoreWood = 3, ClearLairs = 4, HoldNights = 5 }

    public sealed class Contract
    {
        public ContractKind Kind;
        public int IssuedDay, DueDay;
        public float Target, Baseline, Progress;
        public string Title, RewardText, RewardResource;
        public float RewardAmount;
    }

    /// <summary>
    /// 运行时遥测。只收「能判定问题」的字段，不收玩家内容（房间名、聊天、存档）。
    /// </summary>
    [Serializable]
    public class TelemetrySection
    {
        /// <summary>上传到大厅服务器。关掉后仍然写本地 IFZ.Telemetry.jsonl，方便现场取证。</summary>
        public bool Enabled = true;
        /// <summary>自定义上报地址；留空则用联机大厅的第一个地址。</summary>
        public string Endpoint = "";
    }

    [Serializable]
    public class ContractSection
    {
        public bool Enabled = true;
        public int DaysBetween = 3;
        public int DueDays = 3;
        public float FoodTarget = 120f;
        public float AmmoTarget = 90f;
        public float WoodTarget = 80f;
        public int LairsTarget = 4;
        public int NightsTarget = 3;
        public float RewardAmount = 30f;
    }

    /// <summary>
    /// Daily chores with a next step and a real payout. Progress comes from the live stockroom
    /// and the lair counter, not from a timer: an unknown reading (-1) makes that chore
    /// ineligible so a player can never be handed free supplies by a broken probe (F-009).
    /// Shown on the existing HUD line and settled through the existing decision panel -
    /// no extra window, no new prefab.
    /// </summary>
    public static class ContractBoard
    {
        public static ContractSection Settings { get; private set; }
        public static bool Armed { get; private set; }
        public static Contract Active { get; private set; }
        public static int Issued { get; private set; }
        public static int Completed { get; private set; }
        public static int Failed { get; private set; }
        public static int NextIssueDay { get; private set; }

        private static int _lastDay = -1;
        private static float _lastNow = -1f;

        /// <summary>Test seam: the host asserts payouts without a stockroom.</summary>
        public static Func<string, float, bool> RewardSink;

        public static void ResetSession()
        {
            Active = null;
            Issued = Completed = Failed = 0;
            _lastDay = -1;
            _lastNow = -1f;
            NextIssueDay = 0;
        }

        internal static ContractProgress Capture()
        {
            Contract c = Active;
            return new ContractProgress
            {
                LastDay = _lastDay, NextIssueDay = NextIssueDay, Issued = Issued, Completed = Completed, Failed = Failed,
                Active = c == null ? null : new ContractProgressEntry { Kind = (int)c.Kind, IssuedDay = c.IssuedDay,
                    DueDay = c.DueDay, Target = c.Target, Baseline = c.Baseline, Progress = c.Progress,
                    RewardResource = c.RewardResource, RewardAmount = c.RewardAmount }
            };
        }

        internal static void Restore(ContractProgress progress, float now, int day, ContractSection settings)
        {
            Settings = settings; Armed = settings != null && settings.Enabled;
            ResetSession();
            if (progress == null || !Armed) return;
            _lastDay = Math.Min(progress.LastDay, day); _lastNow = now;
            NextIssueDay = progress.NextIssueDay; Issued = progress.Issued;
            Completed = progress.Completed; Failed = progress.Failed;
            ContractProgressEntry c = progress.Active;
            if (c != null) Active = new Contract { Kind = (ContractKind)c.Kind, IssuedDay = c.IssuedDay,
                DueDay = c.DueDay, Target = c.Target, Baseline = c.Baseline, Progress = c.Progress,
                RewardResource = c.RewardResource, RewardAmount = c.RewardAmount,
                Title = TitleFor((ContractKind)c.Kind, c.Target), RewardText = RewardTextFor(c.RewardResource, c.RewardAmount) };
        }

        public static void Arm(ContractSection settings, int today)
        {
            Settings = settings;
            Armed = settings != null && settings.Enabled;
            ResetSession();
            _lastDay = today;
            NextIssueDay = Armed ? today + 1 : 0;
        }

        internal static void Reconfigure(ContractSection settings)
        {
            Settings = settings;
            Armed = settings != null && settings.Enabled;
        }

        public static void Disarm()
        {
            Armed = false;
            Settings = null;
            Active = null;
            NextIssueDay = 0;
        }

        /// <summary>Readings: food, ammo, wood, lairs. -1 means "probe failed".</summary>
        public static bool OnDay(int day, float food, float ammo, float wood, int lairs)
        {
            return OnDay(day, food, ammo, wood, lairs, GameBridge.Now);
        }

        public static bool OnDay(int day, float food, float ammo, float wood, int lairs, float now)
        {
            return AdvanceClock(day, now) && EvaluateDay(day, food, ammo, wood, lairs);
        }

        internal static void Poll(int day, float now)
        {
            // Observe every clock sample, including same-day save rewinds. Stock is
            // consumed only at a day change and must be sampled before any payout.
            if (!AdvanceClock(day, now)) return;
            float food = GameBridge.ResourceQuantity("res_food_rations");
            float ammo = GameBridge.ResourceQuantity("res_ammo");
            float wood = GameBridge.ResourceQuantity("res_wood");
            int lairs = SecurityPatches.Applied ? SecurityControl.LairsCleared : -1;
            EvaluateDay(day, food, ammo, wood, lairs);
        }

        private static bool AdvanceClock(int day, float now)
        {
            ContractSection s = Settings;
            if (!Armed || s == null || !s.Enabled) return false;
            if (_lastDay < 0)
            {
                _lastDay = day;
                _lastNow = now;
                NextIssueDay = day + 1;
                return false;
            }
            // 同一天内读档也会使 GameplayTime 回退，必须先于每日去重检测。
            bool rewound = now < _lastNow || day < _lastDay;
            _lastNow = now;
            if (rewound)
            {
                _lastDay = day;
                Active = null;
                NextIssueDay = day + Math.Max(1, s.DaysBetween);
                return false;
            }
            return day != _lastDay;
        }

        private static bool EvaluateDay(int day, float food, float ammo, float wood, int lairs)
        {
            ContractSection s = Settings;
            _lastDay = day;

            bool changed = false;
            if (Active != null)
            {
                if (Active.Kind == ContractKind.ClearLairs && lairs < 0)
                {
                    ModPackLog.Info("cancelled lair chore: security counter unavailable");
                    Active = null;
                    changed = true;
                }
                else
                {
                    Active.Progress = ProgressOf(Active, day, food, ammo, wood, lairs, s);
                    if (Active.Progress >= Active.Target) { Settle(true); changed = true; }
                    else if (day > Active.DueDay) { Settle(false); changed = true; }
                }
            }
            if (Active == null && day >= NextIssueDay)
            {
                Contract next = Issue(day, food, ammo, wood, lairs, s);
                if (next != null)
                {
                    Active = next;
                    Issued++;
                    NextIssueDay = day + Math.Max(1, s.DaysBetween);
                    changed = true;
                }
                else NextIssueDay = day + 1;   // probes unavailable - retry tomorrow, never free
            }
            return changed;
        }

        private static Contract Issue(int day, float food, float ammo, float wood, int lairs, ContractSection s)
        {
            // Only chores whose probe is known can be issued.
            bool[] ok = { true, food >= 0f, ammo >= 0f, wood >= 0f, lairs >= 0 };
            ContractKind[] kinds = { ContractKind.HoldNights, ContractKind.StoreFood,
                                     ContractKind.StoreAmmo, ContractKind.StoreWood,
                                     ContractKind.ClearLairs };
            float[] targets = { s.NightsTarget, s.FoodTarget, s.AmmoTarget, s.WoodTarget, s.LairsTarget };
            float[] bases = { day, food, ammo, wood, lairs };

            int eligible = 0;
            for (int i = 0; i < kinds.Length; i++) if (ok[i]) eligible++;
            if (eligible == 0) return null;
            int pick = (int)(DeterministicRoll(day) * eligible);
            int slot = -1;
            for (int i = 0; i < kinds.Length; i++)
            {
                if (!ok[i]) continue;
                if (pick == 0) { slot = i; break; }
                pick--;
            }
            if (slot < 0) return null;

            ContractKind kind = kinds[slot];
            return new Contract
            {
                Kind = kind,
                IssuedDay = day,
                DueDay = day + Math.Max(1, s.DueDays),
                Target = Math.Max(1f, targets[slot]),
                Baseline = bases[slot],
                Progress = 0f,
                Title = TitleFor(kind, Math.Max(1f, targets[slot])),
                RewardText = RewardTextFor(RewardResourceFor(kind), s.RewardAmount),
                RewardResource = RewardResourceFor(kind),
                RewardAmount = s.RewardAmount
            };
        }

        private static float ProgressOf(Contract c, int day, float food, float ammo, float wood,
                                        int lairs, ContractSection s)
        {
            switch (c.Kind)
            {
                case ContractKind.StoreFood: return food < 0f ? 0f : Math.Max(0f, food - c.Baseline);
                case ContractKind.StoreAmmo: return ammo < 0f ? 0f : Math.Max(0f, ammo - c.Baseline);
                case ContractKind.StoreWood: return wood < 0f ? 0f : Math.Max(0f, wood - c.Baseline);
                case ContractKind.ClearLairs: return Math.Max(0f, lairs - c.Baseline);
                case ContractKind.HoldNights: return Math.Max(0f, day - c.Baseline);
                default: return 0f;
            }
        }

        private static void Settle(bool success)
        {
            Contract c = Active;
            if (c == null) return;
            if (success)
            {
                bool paid = RewardSink != null
                    ? RewardSink(c.RewardResource, c.RewardAmount)
                    : ContractPatches.Pay(c.RewardResource, c.RewardAmount);
                if (!paid)
                {
                    ModPackLog.Warn("contract reward pending | " + c.RewardResource
                                    + " amount=" + c.RewardAmount.ToString("0"));
                    return;
                }
                Completed++;
            }
            else Failed++;
            Active = null;
            DecisionPanel.Push(new Decision
            {
                Id = "chore_" + c.IssuedDay + "_" + (int)c.Kind,
                Title = success ? "差事完成" : "差事逾期",
                Body = success
                    ? c.Title + "已办妥，奖励已经进库房。\n" + c.RewardText
                    : c.Title + "未在限期内完成，没有发放奖励。",
                ExpiresOnDay = _lastDay + 2,
                Options = { new DecisionOption { Label = "知道了" } }
            });
        }

        /// <summary>One line of plain language for the existing HUD status row.</summary>
        public static string StatusLine()
        {
            if (!Armed || Active == null) return "今日没有差事 · 先把手头的事忙完";
            Contract c = Active;
            string left = Math.Max(0f, c.Target - c.Progress).ToString("0");
            string unit = UnitFor(c.Kind);
            int days = Math.Max(0, c.DueDay - Today);
            return "今日差事 · " + c.Title + "，还差 " + left + unit
                   + " · 剩 " + days + " 天";
        }

        private static int Today { get { return _lastDay < 0 ? 0 : _lastDay; } }

        public static string UnitFor(ContractKind kind)
        {
            switch (kind)
            {
                case ContractKind.StoreFood:
                case ContractKind.StoreWood: return " 份";
                case ContractKind.StoreAmmo: return " 发";
                case ContractKind.ClearLairs: return " 处";
                case ContractKind.HoldNights: return " 夜";
                default: return "";
            }
        }

        public static string TitleFor(ContractKind kind, float target)
        {
            // Same floor as ContractBoard.Issue's Target - the title and the completion
            // check must never disagree after a user edits a target below 1.
            string n = Math.Max(1f, target).ToString("0");
            switch (kind)
            {
                case ContractKind.StoreFood: return "再攒 " + n + " 份口粮";
                case ContractKind.StoreAmmo: return "把弹药补上 " + n + " 发";
                case ContractKind.StoreWood: return "再囤 " + n + " 份木料";
                case ContractKind.ClearLairs: return "清掉 " + n + " 处巢穴";
                case ContractKind.HoldNights: return "安稳守过 " + n + " 夜";
                default: return "照看营地";
            }
        }

        private static string RewardTextFor(string resource, float amount)
        {
            // "多了 N 份补给" left the player guessing; the reward deliberately differs
            // from the resource the chore asked for, so name it.
            return "库房里多了 " + amount.ToString("0") + " 份" + Word(resource) + "。";
        }

        /// <summary>Player-facing name for a resource id (no res_ prefix ever shown).</summary>
        private static string Word(string resource)
        {
            switch (resource)
            {
                case "res_food_rations": return "口粮";
                case "res_ammo": return "弹药";
                case "res_wood": return "木料";
                case "res_fuel": return "燃料";
                case "res_drugs": return "药品";
                default: return "补给";
            }
        }

        internal static string RewardResourceFor(ContractKind kind)
        {
            // Internal ids stay in code; the player only ever sees RewardTextFor().
            return kind == ContractKind.StoreAmmo ? "res_food_rations" : "res_ammo";
        }

        public static float DeterministicRoll(int day)
        {
            float v = (day * 0.7548776662f + 0.19f) % 1f;
            return v < 0f ? v + 1f : v;
        }
    }

    public static class ContractPatches
    {
        private static bool _armed;
        private static ContractSection _s;

        public static bool Armed { get { return _armed; } }

        public static void ResetSession()
        {
            ContractBoard.ResetSession();
            DecisionPanel.RemoveByIdPrefix("chore_");
        }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled) { RemoveAll(); return 0; }
            ContractSection section = cfg.Contracts;
            if (section == null || !section.Enabled) { RemoveAll(); return 0; }
            _s = section;
            if (_armed && ContractBoard.Armed) ContractBoard.Reconfigure(section);
            else ContractBoard.Arm(section, GameBridge.Day);
            _armed = true;
            ModPackLog.Info("daily chores armed | every " + section.DaysBetween
                            + " days, due in " + section.DueDays);
            return 1;
        }

        public static void RemoveAll()
        {
            _armed = false;
            _s = null;
            ContractBoard.Disarm();
            ResetSession();
        }

        public static void Tick()
        {
            if (!_armed || _s == null || GameplayPersistence.NativeSaveInProgress) return;
            float now = GameBridge.Now;
            if (now <= 0f) return;   // unknown clock: a 0 sample would cancel the active chore as a rewind
            ContractBoard.Poll(GameBridge.Day, now);
        }

        public static bool Pay(string resource, float amount)
        {
            bool paid = GameBridge.AddResource(resource, amount);
            if (!paid)
                ModPackLog.Warn("chore reward could not be stocked");
            return paid;
        }
    }
}
