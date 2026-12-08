using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Faction politics: the colony is not one happy family. Named citizens belong to three
    /// blocs (workers, soldiers, old-timers). Every few days the unhappiest bloc raises a
    /// demand; the player concedes (pays real resources), refuses (loyalty), or suppresses
    /// (loyalty, but a short strike holiday). Low loyalty makes that bloc work slower, and the
    /// soldiers may refuse to fire. Nothing here exists in vanilla: vanilla has laws, but no
    /// factions, no demands, no strikes, no internal legitimacy.
    ///
    /// Verified consumers: Character.WorkerEfficiencyModifier (work speed), Character.Name /
    /// CharacterInfo.Age / IsSoldier / IsChild (bloc membership), CharacterFightHandler.
    /// CanAttackThisFrame (soldier refusal), StockroomsController.TryRemoveResource (concessions).
    /// </summary>
    [Serializable]
    public class FactionSection
    {
        public bool Enabled = true;
        public float InitialLoyalty = 0.60f;
        public int DaysBetweenDemands = 8;
        public int DemandExpiryDays = 3;
        public float ConcedeGain = 0.15f;
        public float RefuseLoss = 0.12f;
        public float SuppressLoss = 0.25f;
        public int SuppressComplianceDays = 5;
        public float RecoveryPerDay = 0.01f;
        public float StrikeThreshold = 0.30f;
        public float StrikeEfficiency = 0.70f;
        public float HighLoyaltyThreshold = 0.80f;
        public float HighLoyaltyBonus = 0.05f;
        public float SoldierRefusalChance = 0.35f;
        public int OldTimerAge = 45;
        public float WorkerFoodCost = 15f;
        public float SoldierAmmoCost = 25f;
        public float OldTimerFuelCost = 12f;
    }

    public enum Faction { None = 0, Workers = 1, Soldiers = 2, OldTimers = 3 }

    /// <summary>Pure loyalty math, no Unity objects.</summary>
    public static class FactionMath
    {
        public static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        public static Faction Classify(bool isSoldier, bool isChild, int age, int oldTimerAge)
        {
            if (isChild) return Faction.None;
            if (isSoldier) return Faction.Soldiers;
            if (age > 0 && age >= oldTimerAge) return Faction.OldTimers;
            return Faction.Workers;
        }

        public static float AfterConcede(float loyalty, FactionSection s)
        {
            if (s == null) return loyalty;
            return Clamp01(loyalty + s.ConcedeGain);
        }

        public static float AfterRefuse(float loyalty, FactionSection s)
        {
            if (s == null) return loyalty;
            return Clamp01(loyalty - s.RefuseLoss);
        }

        public static float AfterSuppress(float loyalty, FactionSection s)
        {
            if (s == null) return loyalty;
            return Clamp01(loyalty - s.SuppressLoss);
        }

        public static float AfterRecovery(float loyalty, int days, FactionSection s)
        {
            if (s == null || days <= 0) return loyalty;
            return Clamp01(loyalty + s.RecoveryPerDay * days);
        }

        public static bool Striking(float loyalty, bool compliant, FactionSection s)
        {
            if (s == null || compliant) return false;
            return loyalty < s.StrikeThreshold;
        }

        public static float EfficiencyMultiplier(float loyalty, bool compliant, FactionSection s)
        {
            if (s == null) return 1f;
            if (Striking(loyalty, compliant, s)) return s.StrikeEfficiency;
            if (loyalty >= s.HighLoyaltyThreshold) return 1f + s.HighLoyaltyBonus;
            return 1f;
        }

        public static string FactionName(Faction f)
        {
            switch (f)
            {
                case Faction.Workers: return "工人";
                case Faction.Soldiers: return "士兵";
                case Faction.OldTimers: return "老住户";
                default: return "无人";
            }
        }

        /// <summary>Internal resource id used for the actual stockroom withdrawal.</summary>
        public static string DemandResourceId(Faction f)
        {
            switch (f)
            {
                case Faction.Soldiers: return "res_ammo";
                case Faction.OldTimers: return "res_fuel";
                default: return "res_food_rations";
            }
        }

        /// <summary>Player-facing name; the raw resource id never appears in the prompt.</summary>
        public static string DemandResourceName(Faction f)
        {
            switch (f)
            {
                case Faction.Soldiers: return "弹药";
                case Faction.OldTimers: return "燃料";
                default: return "口粮";
            }
        }

        public static float DemandCost(Faction f, FactionSection s)
        {
            if (s == null) return 0f;
            switch (f)
            {
                case Faction.Soldiers: return s.SoldierAmmoCost;
                case Faction.OldTimers: return s.OldTimerFuelCost;
                default: return s.WorkerFoodCost;
            }
        }
    }

    public sealed class FactionState
    {
        public Faction Faction;
        public float Loyalty;
        public int ComplianceUntilDay;
    }

    /// <summary>Independent colony ledgers; native player fraction does not imply shared politics.</summary>
    public static class FactionControl
    {
        private sealed class Ledger
        {
            internal readonly Dictionary<Faction, FactionState> States = new Dictionary<Faction, FactionState>();
            internal int LastDay = -1, LastDemandDay = -1, DemandExpiresOnDay = -1;
            internal Faction DemandFaction;
            internal int Conceded, Refused, Suppressed, StrikeDays;
        }
        private static readonly Dictionary<string, Ledger> Colonies = new Dictionary<string, Ledger>(StringComparer.Ordinal);
        [ThreadStatic] private static string _owner;
        private static string Owner { get { return _owner ?? GameplayColonies.LocalOwner; } }
        private static Ledger Current
        {
            get
            {
                Ledger ledger; string owner = Owner;
                if (!Colonies.TryGetValue(owner, out ledger)) Colonies[owner] = ledger = new Ledger();
                return ledger;
            }
        }
        private static Dictionary<Faction, FactionState> States { get { return Current.States; } }
        private static int _lastDay { get { return Current.LastDay; } set { Current.LastDay = value; } }
        private static int _lastDemandDay { get { return Current.LastDemandDay; } set { Current.LastDemandDay = value; } }
        private static Faction _demandFaction { get { return Current.DemandFaction; } set { Current.DemandFaction = value; } }
        private static int _demandExpiresOnDay { get { return Current.DemandExpiresOnDay; } set { Current.DemandExpiresOnDay = value; } }
        private static int _conceded { get { return Current.Conceded; } set { Current.Conceded = value; } }
        private static int _refused { get { return Current.Refused; } set { Current.Refused = value; } }
        private static int _suppressed { get { return Current.Suppressed; } set { Current.Suppressed = value; } }
        private static int _strikeDays { get { return Current.StrikeDays; } set { Current.StrikeDays = value; } }

        public static int Conceded { get { return _conceded; } }
        public static int Refused { get { return _refused; } }
        public static int Suppressed { get { return _suppressed; } }
        public static int StrikeDays { get { return _strikeDays; } }
        public static bool HasDemand { get { return _demandFaction != Faction.None; } }
        public static Faction DemandFaction { get { return _demandFaction; } }

        public static void Reset()
        {
            Colonies.Clear(); _owner = null;
        }

        public static void Seed(FactionSection s)
        {
            if (s == null) return;
            Ensure(Faction.Workers, s);
            Ensure(Faction.Soldiers, s);
            Ensure(Faction.OldTimers, s);
        }

        private static FactionState Ensure(Faction f, FactionSection s)
        {
            FactionState st;
            if (!States.TryGetValue(f, out st))
            {
                st = new FactionState
                {
                    Faction = f,
                    Loyalty = s == null ? 0.6f : s.InitialLoyalty,
                };
                States[f] = st;
            }
            return st;
        }

        public static float Loyalty(Faction f)
        {
            FactionState st;
            return States.TryGetValue(f, out st) ? st.Loyalty : 0f;
        }

        public static bool IsCompliant(Faction f, int day)
        {
            FactionState st;
            return States.TryGetValue(f, out st) && st.ComplianceUntilDay > day;
        }

        /// <summary>Which bloc a named citizen belongs to right now.</summary>
        public static Faction FactionOf(object character, FactionSection s)
        {
            if (character == null || s == null) return Faction.None;
            if (!GameBridge.IsPlayer(character)) return Faction.None;
            if (GameBridge.CharacterTypeOf(character) != 0) return Faction.None; // human only
            bool soldier = IsTrue(GameBridge.Member(character, "IsSoldier"));
            bool child = IsTrue(GameBridge.Member(character, "IsChild"));
            int age = AgeOf(character);
            return FactionMath.Classify(soldier, child, age, s.OldTimerAge);
        }

        /// <summary>Work-speed multiplier from the citizen's bloc loyalty.</summary>
        public static float EfficiencyMultiplier(object character, int day, FactionSection s)
        {
            if (s == null) return 1f;
            Faction f = FactionOf(character, s);
            if (f == Faction.None) return 1f;
            string keep = _owner; _owner = GameplayColonies.OwnerOf(character);
            try
            {
                FactionState st = Ensure(f, s);
                return FactionMath.EfficiencyMultiplier(st.Loyalty, st.ComplianceUntilDay > day, s);
            }
            finally { _owner = keep; }
        }

        /// <summary>Deterministic per-soldier refusal roll; no per-frame randomness.</summary>
        public static bool SoldierRefuses(object character, int day, FactionSection s)
        {
            if (s == null || character == null || !GameBridge.IsPlayer(character)) return false;
            if (!IsTrue(GameBridge.Member(character, "IsSoldier"))) return false;
            string keep = _owner; _owner = GameplayColonies.OwnerOf(character);
            try
            {
                FactionState st = Ensure(Faction.Soldiers, s);
                if (st.ComplianceUntilDay > day || st.Loyalty >= s.StrikeThreshold) return false;
                float chance = s.SoldierRefusalChance * (1f - st.Loyalty);
                return chance > 0f && StableBucket(character) < (int)(chance * 100f);
            }
            finally { _owner = keep; }
        }

        internal static void OnDayFor(string owner, int day, FactionSection settings)
        {
            string keep = _owner; _owner = owner;
            try { OnDay(day, settings); }
            finally { _owner = keep; }
        }

        /// <summary>Advances recovery, counts strike-days and raises one demand when due.</summary>
        public static void OnDay(int day, FactionSection s)
        {
            if (s == null || day <= 0) return;
            if (_lastDay < 0)
            {
                _lastDay = day;
                _lastDemandDay = day;
                Seed(s);
                return;
            }
            // F-008: a loaded save rewinds the day counter. Re-anchor instead of freezing.
            if (day < _lastDay)
            {
                _lastDay = day;
                _lastDemandDay = day;
                return;
            }
            if (day == _lastDay) return;

            int elapsed = day - _lastDay;
            _lastDay = day;
            foreach (FactionState st in States.Values)
                st.Loyalty = FactionMath.AfterRecovery(st.Loyalty, elapsed, s);

            bool anyStrike = false;
            foreach (FactionState st in States.Values)
                if (st.Loyalty < s.StrikeThreshold && st.ComplianceUntilDay <= day) anyStrike = true;
            if (anyStrike) _strikeDays++;
            if (_demandFaction != Faction.None && day > _demandExpiresOnDay)
                ResolveRefuse(_demandFaction, s);

            if (_demandFaction == Faction.None && day - _lastDemandDay >= s.DaysBetweenDemands)
                StartDemand(day, s);
        }

        private static void StartDemand(int day, FactionSection s)
        {
            Faction f = LowestFaction(s);
            CreateDemand(f, day, day + s.DemandExpiryDays, s);
        }

        private static void CreateDemand(Faction f, int day, int expiresOnDay, FactionSection s)
        {
            Ensure(f, s);
            _demandFaction = f;
            _lastDemandDay = day;
            _demandExpiresOnDay = expiresOnDay;
            string owner = Owner;
            if (owner != GameplayColonies.LocalOwner) return;

            Decision d = new Decision
            {
                Id = "faction_" + owner + "_" + f + "_" + day,
                Title = FactionMath.FactionName(f) + "提出诉求",
                Body = DemandBody(f, Loyalty(f), s, GameBridge.Day,
                    IsCompliant(f, GameBridge.Day) ? Ensure(f, s).ComplianceUntilDay : 0),
                ExpiresOnDay = expiresOnDay,
                Hint = "逾期视为拒绝。",
                OnExpire = delegate { ExpireFor(owner, f, day, s); },
                OnCancel = delegate { CancelFor(owner, f, day); }
            };
            d.Options.Add(new DecisionOption
            {
                Label = "让步",
                Detail = "交付 " + FactionMath.DemandCost(f, s).ToString("0.##") + " "
                         + FactionMath.DemandResourceName(f) + "，提高忠诚度。库存不足时视为拒绝。",
                Resolve = delegate { ResolveFor(owner, f, day, 0, s); }
            });
            d.Options.Add(new DecisionOption
            {
                Label = "拒绝",
                Detail = "保留物资，忠诚度下降。",
                Resolve = delegate { ResolveFor(owner, f, day, 1, s); }
            });
            d.Options.Add(new DecisionOption
            {
                Label = "压下",
                Detail = "暂保 " + s.SuppressComplianceDays + " 天服从，忠诚度降幅更大。",
                Resolve = delegate { ResolveFor(owner, f, day, 2, s); }
            });
            DecisionPanel.Push(d);
            ModPackLog.Info("faction demand | " + f + " | day=" + day
                            + " | loyalty=" + Loyalty(f).ToString("0.00"));
        }

        private static Faction LowestFaction(FactionSection s)
        {
            Faction best = Faction.Workers;
            float lowest = float.MaxValue;
            Faction[] all = { Faction.Workers, Faction.Soldiers, Faction.OldTimers };
            for (int i = 0; i < all.Length; i++)
            {
                FactionState st = Ensure(all[i], s);
                if (st.Loyalty < lowest)
                {
                    lowest = st.Loyalty;
                    best = all[i];
                }
            }
            return best;
        }

        public static void ResolveConcede(Faction f, FactionSection s)
        {
            if (s == null || f == Faction.None) return;
            FactionState st = Ensure(f, s);
            string resource = FactionMath.DemandResourceId(f);
            float cost = FactionMath.DemandCost(f, s);
            bool paid = GameplayColonies.Consume(Owner, resource, cost);
            if (!paid)
            {
                // A paid option that silently fails is worse than a disabled one: the panel
                // closes and the player believes the deal went through.
                ModPackHud.SetStatus("让步没成：库房里不够 " + cost.ToString("0")
                                     + " " + NetTreasury.Word(resource), 25f);
                ModPackLog.Warn("faction concession not paid | " + f
                                + " wanted " + cost.ToString("0") + " " + resource);
                ResolveRefuse(f, s);
                return;
            }
            st.Loyalty = FactionMath.AfterConcede(st.Loyalty, s);
            _conceded++;
            ClearDemand();
        }

        public static void ResolveRefuse(Faction f, FactionSection s)
        {
            if (s == null || f == Faction.None) return;
            FactionState st = Ensure(f, s);
            st.Loyalty = FactionMath.AfterRefuse(st.Loyalty, s);
            _refused++;
            ClearDemand();
        }

        public static void ResolveSuppress(Faction f, FactionSection s)
        {
            if (s == null || f == Faction.None) return;
            FactionState st = Ensure(f, s);
            st.Loyalty = FactionMath.AfterSuppress(st.Loyalty, s);
            int today = _lastDay > 0 ? _lastDay : GameBridge.Day;
            st.ComplianceUntilDay = today + s.SuppressComplianceDays;
            _suppressed++;
            ClearDemand();
        }

        private static void ClearDemand()
        {
            _demandFaction = Faction.None;
            _demandExpiresOnDay = -1;
        }

        private static void CancelFor(string owner, Faction faction, int issuedDay)
        {
            Ledger ledger;
            if (!Colonies.TryGetValue(owner, out ledger) || ledger.DemandFaction != faction || ledger.LastDemandDay != issuedDay) return;
            ledger.DemandFaction = Faction.None; ledger.DemandExpiresOnDay = -1;
        }

        private static void ExpireFor(string owner, Faction faction, int issuedDay, FactionSection settings)
        {
            Ledger ledger;
            if (!Colonies.TryGetValue(owner, out ledger) || ledger.DemandFaction != faction || ledger.LastDemandDay != issuedDay) return;
            string keep = _owner; _owner = owner;
            try { ResolveRefuse(faction, settings); }
            finally { _owner = keep; }
        }

        internal static string ResolveFor(string owner, Faction faction, int issuedDay, byte choice, FactionSection settings)
        {
            Ledger ledger;
            if (settings == null || !settings.Enabled || !Colonies.TryGetValue(owner, out ledger)
                || ledger.DemandFaction != faction || faction == Faction.None || ledger.LastDemandDay != issuedDay
                || GameBridge.Day > ledger.DemandExpiresOnDay || choice > 2)
                return "这条诉求已失效，请查看最新的派系消息。";
            string keep = _owner; _owner = owner;
            try
            {
                if (choice == 0) ResolveConcede(faction, settings);
                else if (choice == 1) ResolveRefuse(faction, settings);
                else ResolveSuppress(faction, settings);
                DecisionPanel.RemoveByIdPrefix("faction_" + owner + "_");
                return null;
            }
            finally { _owner = keep; }
        }

        internal static FactionProgress Capture()
        {
            var data = new FactionProgress
            {
                LastDay = _lastDay, LastDemandDay = _lastDemandDay, DemandFaction = (int)_demandFaction,
                DemandExpiresOnDay = _demandExpiresOnDay, Conceded = _conceded, Refused = _refused,
                Suppressed = _suppressed, StrikeDays = _strikeDays
            };
            foreach (FactionState state in States.Values)
                data.Factions.Add(new FactionProgressEntry
                { Faction = (int)state.Faction, Loyalty = state.Loyalty, ComplianceUntilDay = state.ComplianceUntilDay });
            return data;
        }

        internal static FactionProgress CaptureFor(string owner)
        {
            string keep = _owner; _owner = owner;
            try { return Capture(); }
            finally { _owner = keep; }
        }

        internal static Dictionary<string, FactionProgress> CaptureAll()
        {
            var result = new Dictionary<string, FactionProgress>(StringComparer.Ordinal);
            foreach (string owner in new List<string>(Colonies.Keys)) result[owner] = CaptureFor(owner);
            return result;
        }

        internal static void RestoreAll(Dictionary<string, FactionProgress> colonies, FactionProgress legacy, int day, FactionSection settings)
        {
            if (colonies == null || colonies.Count == 0)
                colonies = new Dictionary<string, FactionProgress> { { GameplayColonies.HostOwner, legacy } };
            foreach (KeyValuePair<string, FactionProgress> colony in colonies)
            {
                string keep = _owner; _owner = colony.Key;
                try { Restore(colony.Value, day, settings); }
                finally { _owner = keep; }
            }
        }

        internal static void Restore(FactionProgress data, int day, FactionSection section)
        {
            LoadLedger(data);
            Seed(section);
            if (data.DemandFaction == 0) return;
            Faction faction = (Faction)data.DemandFaction;
            if (data.DemandExpiresOnDay >= 0 && day > data.DemandExpiresOnDay)
                ResolveRefuse(faction, section);
            else
                CreateDemand(faction, data.LastDemandDay, data.DemandExpiresOnDay, section);
        }

        internal static void ApplyRemote(string owner, FactionProgress data)
        {
            string keep = _owner; _owner = owner;
            try { LoadLedger(data); }
            finally { _owner = keep; }
        }

        private static void LoadLedger(FactionProgress data)
        {
            _lastDay = data.LastDay; _lastDemandDay = data.LastDemandDay;
            _demandFaction = (Faction)data.DemandFaction; _demandExpiresOnDay = data.DemandExpiresOnDay;
            _conceded = data.Conceded; _refused = data.Refused;
            _suppressed = data.Suppressed; _strikeDays = data.StrikeDays;
            States.Clear();
            foreach (FactionProgressEntry entry in data.Factions)
                States[(Faction)entry.Faction] = new FactionState
                { Faction = (Faction)entry.Faction, Loyalty = entry.Loyalty, ComplianceUntilDay = entry.ComplianceUntilDay };
        }

        public static string StatsLine()
        {
            return "factions | w=" + Loyalty(Faction.Workers).ToString("0.00")
                   + " s=" + Loyalty(Faction.Soldiers).ToString("0.00")
                   + " o=" + Loyalty(Faction.OldTimers).ToString("0.00")
                   + " demands=" + (_conceded + _refused + _suppressed)
                   + " strikeDays=" + _strikeDays;
        }

        private static bool IsTrue(object value)
        {
            return value is bool && (bool)value;
        }

        private static int AgeOf(object character)
        {
            object info = GameBridge.Member(character, "CharacterInfo");
            if (info == null) return -1;
            object age = GameBridge.Member(info, "Age");
            return age is int ? (int)age : -1;
        }

        private static int StableBucket(object character)
        {
            object id = GameBridge.Member(character, "Id");
            string key = id as string;
            if (string.IsNullOrEmpty(key))
            {
                object name = GameBridge.Member(character, "Name");
                key = name as string;
            }
            if (string.IsNullOrEmpty(key)) key = "citizen";
            int hash = 17;
            for (int i = 0; i < key.Length; i++) hash = hash * 31 + key[i];
            int bucket = hash % 100;
            return bucket < 0 ? -bucket : bucket;
        }

        internal static string DemandBody(Faction f)
        {
            return DemandBody(f, Loyalty(f), FactionPatches.Settings ?? new FactionSection(), GameBridge.Day, 0);
        }

        internal static string DemandBody(Faction f, float loyalty, FactionSection s, int day, int compliantUntil)
        {
            if (s == null) return "当前派系规则尚未同步，请等待房主状态。";
            string text = FactionMath.FactionName(f) + "当前忠诚度 " + Percent(loyalty)
                + "。按诉求间隔，由忠诚度最低的派系提出本次要求。\n"
                + "让步：交付 " + FactionMath.DemandCost(f, s).ToString("0.##") + " "
                + FactionMath.DemandResourceName(f) + "，忠诚度增加 " + Percent(s.ConcedeGain)
                + "，至 " + Percent(FactionMath.AfterConcede(loyalty, s)) + "。库存不足按拒绝处理。\n"
                + "拒绝或逾期：忠诚度减少 " + Percent(s.RefuseLoss) + "，至 "
                + Percent(FactionMath.AfterRefuse(loyalty, s)) + "。\n"
                + "压下：忠诚度减少 " + Percent(s.SuppressLoss) + "，至 "
                + Percent(FactionMath.AfterSuppress(loyalty, s)) + "，并维持 " + s.SuppressComplianceDays + " 天服从。\n"
                + "没有强制服从时，忠诚度低于 " + Percent(s.StrikeThreshold) + "，工作效率为 "
                + Percent(s.StrikeEfficiency) + "；达到 " + Percent(s.HighLoyaltyThreshold)
                + " 时效率增加 " + Percent(s.HighLoyaltyBonus) + "。每天忠诚度恢复 " + Percent(s.RecoveryPerDay) + "。";
            if (f == Faction.Soldiers)
                text += "\n士兵低于阈值时按身份作稳定拒射判定，当前判定比例 "
                    + Percent(s.SoldierRefusalChance * (1f - loyalty)) + "；阈值以上或强制服从期间不触发。";
            if (compliantUntil > day) text += "\n当前强制服从至第 " + compliantUntil + " 天，还剩 " + (compliantUntil - day) + " 天。";
            return text;
        }

        private static string Percent(float value) { return (value * 100f).ToString("0.#") + "%"; }
    }

    public static class FactionPatches
    {
        private const string HarmonyId = "ifz.modpack.faction";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static FactionSection _s;

        public static bool Applied { get { return _applied; } }
        internal static FactionSection Settings { get { return _s; } }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled) { RemoveAll(); return 0; }
            FactionSection section = cfg.Faction;
            if (section == null || !section.Enabled)
            {
                RemoveAll();
                ModPackLog.VerboseInfo("faction layer disabled by config");
                return 0;
            }
            RemoveHooks();

            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            Type fightHandler = ReflectionUtil.FindType("Gameplay.Units.Characters.CharacterFightHandler");
            if (character == null || fightHandler == null)
            {
                ModPackLog.Warn("faction layer skipped: Character/CharacterFightHandler not found");
                return 0;
            }

            _s = section;
            FactionControl.Seed(section);
            int applied = 0;

            // 1. a striking bloc works slower.
            PropertyInfo efficiency = character.GetProperty("WorkerEfficiencyModifier",
                BindingFlags.Public | BindingFlags.Instance);
            MethodInfo efficiencyGet = efficiency == null ? null : efficiency.GetGetMethod();
            if (efficiencyGet != null)
            {
                Harmony.Patch(efficiencyGet, null, new HarmonyMethod(typeof(FactionPatches)
                    .GetMethod("EfficiencyPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 2. a disloyal soldier may refuse to fire.
            MethodInfo canAttack = fightHandler.GetMethod("CanAttackThisFrame",
                BindingFlags.Public | BindingFlags.Instance);
            if (canAttack != null)
            {
                Harmony.Patch(canAttack, new HarmonyMethod(typeof(FactionPatches)
                    .GetMethod("RefusePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("faction layer armed | hooks=" + applied
                            + " demandEvery=" + section.DaysBetweenDemands + "d"
                            + " strike<" + section.StrikeThreshold
                            + " oldTimerAge=" + section.OldTimerAge);
            return applied;
        }

        public static void RemoveAll()
        {
            RemoveHooks();
            ResetSession();
        }

        private static void RemoveHooks()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("faction unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
        }

        public static void ResetSession()
        {
            DecisionPanel.RemoveByIdPrefix("faction_");
            FactionControl.Reset();
            // Other layers share the decision queue; only faction cards belong to this reset.
        }

        public static void Tick()
        {
            // DecisionPanel.Expire is the ONLY auto-settle driver for every card
            // (faction demands, night cards, chore results). It must run for all
            // of them regardless of which gameplay layers are armed - audit F-003.
            if (_applied && _s != null)
            {
                int day = GameBridge.Day;
                foreach (string owner in GameplayColonies.Owners()) FactionControl.OnDayFor(owner, day, _s);
            }
            DecisionPanel.Expire(GameBridge.Day);
        }

        internal static string ResolveRemote(string owner, Faction faction, int issuedDay, byte choice)
        {
            if (!_applied || !NetPatches.WorldAuthority) return "派系系统当前不可用。";
            return FactionControl.ResolveFor(owner, faction, issuedDay, choice, _s);
        }

        public static void EfficiencyPostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return;
            float m = FactionControl.EfficiencyMultiplier(__instance, GameBridge.Day, _s);
            if (m > 1.0001f || m < 0.9999f) __result *= m;
        }

        public static bool RefusePrefix(object __instance)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return true;
            object owner = GameBridge.OwnerOf(__instance);
            if (owner == null) return true;
            return !FactionControl.SoldierRefuses(owner, GameBridge.Day, _s);
        }
    }
}
