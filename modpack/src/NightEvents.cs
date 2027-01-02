using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>What a night disturbance can actually do. Player-facing text never uses these names.</summary>
    public enum NightEffectKind
    {
        None = 0,
        TakeFood = 1, TakeWood = 2, TakeAmmo = 3, TakeFuel = 4,
        GiveFood = 5, GiveAmmo = 6, GiveDrugs = 7,
        SlowWork = 8, MoreFood = 9, BiggerHorde = 10
    }

    public struct NightEffect
    {
        public NightEffectKind Kind;
        public float Amount;
        public NightEffect(NightEffectKind kind, float amount) { Kind = kind; Amount = amount; }
    }

    public enum NightCard
    {
        None = 0, Leak = 1, Rats = 2, DampAmmo = 3, Blackout = 4,
        Trader = 5, Static = 6, Fatigue = 7, Visitors = 8
    }

    public sealed class NightCardSpec
    {
        public NightCard Kind;
        public string Title, Body, OptionA, OptionB;
        public NightEffect[] A, B;
    }

    [Serializable]
    public class DisturbanceSection
    {
        public bool Enabled = true;
        public int MinDaysBetween = 1;
        public int MaxDaysBetween = 2;
        public int TriggerHour = 6;
        public float EffectHours = 12f;
        public float SlowWorkPenalty = 0.10f;
        public float ExtraFoodBurn = 0.12f;
        public float BiggerHordeBonus = 0.15f;
        public int AnswerDays = 1;
    }

    /// <summary>
    /// Small, frequent, player-facing disturbances. Every card has two answers and every answer
    /// changes a real number in the colony - stockroom quantities through GameBridge, or one of
    /// three vanilla methods that already have consumers (worker efficiency, food consumption,
    /// horde size). No new window: cards go through the existing non-blocking decision panel.
    /// </summary>
    public static class DisturbanceDeck
    {
        public static DisturbanceSection Settings { get; private set; }
        public static bool Armed { get; private set; }
        public static NightCard LastCard { get; private set; }
        public static int TotalCards { get; private set; }
        public static int NextCardDay { get; private set; }

        private static float _slowUntil, _hungryUntil, _alertUntil;
        private static float _lastNow = -1f;
        private static int _lastDay = -1;

        public static readonly NightCardSpec[] Cards =
        {
            new NightCardSpec {
                Kind = NightCard.Leak, Title = "后半夜漏雨",
                Body = "仓库顶被风掀开一角，雨水正往口粮堆上滴。",
                OptionA = "连夜上房补顶（用掉 6 份木料）",
                OptionB = "暂不修补（损失 25 份口粮，工作效率降低）",
                A = new[] { new NightEffect(NightEffectKind.TakeWood, 6f) },
                B = new[] { new NightEffect(NightEffectKind.TakeFood, 25f),
                            new NightEffect(NightEffectKind.SlowWork, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Rats, Title = "仓里闹鼠",
                Body = "守夜的人听见粮袋后面有动静，脚印一直通到墙根。",
                OptionA = "守到天亮（消耗 8 份口粮）",
                OptionB = "放任鼠患（损失 30 份口粮）",
                A = new[] { new NightEffect(NightEffectKind.TakeFood, 8f) },
                B = new[] { new NightEffect(NightEffectKind.TakeFood, 30f) } },
            new NightCardSpec {
                Kind = NightCard.DampAmmo, Title = "弹药返潮",
                Body = "靠墙那几箱子弹摸着发凉，得摊开晾一晾。",
                OptionA = "腾出人手晾晒弹药（工作效率降低）",
                OptionB = "封存报废（损失 20 发弹药）",
                A = new[] { new NightEffect(NightEffectKind.SlowWork, 1f) },
                B = new[] { new NightEffect(NightEffectKind.TakeAmmo, 20f) } },
            new NightCardSpec {
                Kind = NightCard.Blackout, Title = "锅炉熄了",
                Body = "锅炉熄火。点火会消耗 12 份燃料；继续停炉会使口粮消耗增加。",
                OptionA = "立即生火（消耗 12 份燃料）",
                OptionB = "继续停炉（口粮消耗增加）",
                A = new[] { new NightEffect(NightEffectKind.TakeFuel, 12f) },
                B = new[] { new NightEffect(NightEffectKind.MoreFood, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Trader, Title = "门口来了辆车",
                Body = "一支路过的车队愿意换点东西，只停到天亮。",
                OptionA = "交易：支付 20 份口粮，获得 25 发弹药",
                OptionB = "拒绝交易：支付 4 份口粮作路费",
                A = new[] { new NightEffect(NightEffectKind.TakeFood, 20f),
                            new NightEffect(NightEffectKind.GiveAmmo, 25f) },
                B = new[] { new NightEffect(NightEffectKind.TakeFood, 4f) } },
            new NightCardSpec {
                Kind = NightCard.Static, Title = "电台里全是杂音",
                Body = "值夜班说频段不对劲，像有什么东西在往外挪。",
                OptionA = "加岗监测（工作效率降低）",
                OptionB = "照常休息（敌群进攻压力增加）",
                A = new[] { new NightEffect(NightEffectKind.SlowWork, 1f) },
                B = new[] { new NightEffect(NightEffectKind.BiggerHorde, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Fatigue, Title = "都熬累了",
                Body = "连着几夜没睡好，上工的人动作都慢了半拍。",
                OptionA = "减少工作安排（工作效率降低）",
                OptionB = "维持工时（口粮消耗增加）",
                A = new[] { new NightEffect(NightEffectKind.SlowWork, 1f) },
                B = new[] { new NightEffect(NightEffectKind.MoreFood, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Visitors, Title = "有人在敲门",
                Body = "三个逃难的人站在门外，最小的那个走不动了。",
                OptionA = "提供 25 份口粮换 2 份药品（居民人数不变）",
                OptionB = "拒绝接纳（敌群进攻压力增加）",
                A = new[] { new NightEffect(NightEffectKind.TakeFood, 25f),
                            new NightEffect(NightEffectKind.GiveDrugs, 2f) },
                B = new[] { new NightEffect(NightEffectKind.BiggerHorde, 1f) } },
        };

        public static NightCardSpec Spec(NightCard kind)
        {
            for (int i = 0; i < Cards.Length; i++) if (Cards[i].Kind == kind) return Cards[i];
            return null;
        }

        /// <summary>Deterministic pick; the roll is injected so the host can assert it.</summary>
        public static NightCardSpec Pick(float roll)
        {
            if (roll < 0f) roll = 0f;
            if (roll >= 1f) roll = 0.999999f;
            int i = (int)(roll * Cards.Length);
            return Cards[i];
        }

        public static void Arm(DisturbanceSection settings, int today)
        {
            Settings = settings;
            Armed = settings != null && settings.Enabled;
            ResetSession();
            _lastDay = today;
            NextCardDay = Armed ? today + Mathf.Max(1, settings.MinDaysBetween) : 0;
        }

        public static void ResetSession()
        {
            LastCard = NightCard.None;
            TotalCards = 0;
            _slowUntil = _hungryUntil = _alertUntil = 0f;
            _lastNow = -1f;
            _lastDay = -1;
            NextCardDay = 0;
        }

        public static void Disarm()
        {
            Armed = false;
            Settings = null;
            NextCardDay = 0;
            _slowUntil = _hungryUntil = _alertUntil = 0f;
        }

        /// <summary>F-008: a loaded save can rewind GameplayTime and the day counter. Re-anchor
        /// instead of freezing, and drop timed effects so an old penalty cannot follow the player
        /// into a new run.</summary>
        public static void Reanchor(float now, int day)
        {
            if (now < _lastNow || day < _lastDay)
            {
                _slowUntil = _hungryUntil = _alertUntil = 0f;
                // audit F-004: the schedule is an absolute future date. After a
                // rewind it must follow the player back, or the deck is silent
                // until the day counter crawls back to the stale value.
                if (Armed && Settings != null)
                    NextCardDay = day + Mathf.Max(1, Settings.MinDaysBetween);
            }
            _lastNow = now;
            _lastDay = day;
        }

        public static NightCardSpec OnHour(int day, int hour, float now, float roll, float scheduleRoll)
        {
            DisturbanceSection s = Settings;
            if (!Armed || s == null || !s.Enabled) return null;
            Reanchor(now, day);
            if (NextCardDay <= 0) NextCardDay = day + Mathf.Max(1, s.MinDaysBetween);
            if (day < NextCardDay || hour != s.TriggerHour) return null;
            NightCardSpec card = Pick(roll);
            if (card == null)
            {
                NextCardDay = day + Mathf.Max(1, s.MinDaysBetween);
                return null;
            }
            LastCard = card.Kind;
            TotalCards++;
            int min = Mathf.Max(1, s.MinDaysBetween);
            int max = Mathf.Max(min, s.MaxDaysBetween);
            NextCardDay = day + min + (int)(Mathf.Clamp01(scheduleRoll) * (max - min + 1));
            return card;
        }

        public static void MarkTimed(NightEffectKind kind, float now, float hours)
        {
            float until = now + Mathf.Max(1f, hours) * GameBridge.HourSeconds;
            switch (kind)
            {
                case NightEffectKind.SlowWork: _slowUntil = Mathf.Max(_slowUntil, until); break;
                case NightEffectKind.MoreFood: _hungryUntil = Mathf.Max(_hungryUntil, until); break;
                case NightEffectKind.BiggerHorde: _alertUntil = Mathf.Max(_alertUntil, until); break;
            }
        }

        private static float Penalty(DisturbanceSection s, float value)
        {
            return Mathf.Clamp(value, 0f, 0.6f);
        }

        public static float EfficiencyFactor(float now)
        {
            DisturbanceSection s = Settings;
            if (!Armed || s == null || now >= _slowUntil) return 1f;
            return 1f - Penalty(s, s.SlowWorkPenalty);
        }

        public static float ConsumptionFactor(float now)
        {
            DisturbanceSection s = Settings;
            if (!Armed || s == null || now >= _hungryUntil) return 1f;
            return 1f + Mathf.Max(0f, s.ExtraFoodBurn);
        }

        public static float AggroFactor(float now)
        {
            DisturbanceSection s = Settings;
            float base0 = 1f;
            if (Armed && s != null && now < _alertUntil)
                base0 += Mathf.Max(0f, s.BiggerHordeBonus);
            // multiplayer tide: the shadow commander raises or lowers horde
            // pressure; same verified consumer (SwarmSpawner.GetAggroPoints).
            if (NetPatches.SessionActive) base0 *= NetPact.Tide;
            return base0;
        }

        /// <summary>Player-visible card. Titles/bodies/options contain no internal identifiers.</summary>
        public static Decision AsDecision(NightCardSpec card, int day)
        {
            DisturbanceSection s = Settings;
            if (card == null || s == null) return null;
            Decision d = new Decision
            {
                Id = "night_" + day + "_" + (int)card.Kind,
                Title = card.Title,
                Body = ClearDescription(card, s),
                ExpiresOnDay = day + Mathf.Max(1, s.AnswerDays),
                Hint = "默认：" + card.OptionB + "。" + (Array.Exists(card.B, e => DisturbancePatches.IsPayment(e.Kind))
                    ? "默认所需物资不足时，结束本事件，不扣物资，也不施加效果。" : "")
            };
            d.Options.Add(new DecisionOption
            {
                Label = card.OptionA,
                Resolve = delegate { ResolveCard(card, true, false); },
                OnResolved = delegate { ShowResolution(card, true); }
            });
            d.Options.Add(new DecisionOption
            {
                Label = card.OptionB,
                Resolve = delegate { ResolveCard(card, false, false); },
                OnResolved = delegate { ShowResolution(card, false); }
            });
            d.OnExpire = delegate { ResolveCard(card, false, true); };
            return d;
        }

        private static string ClearDescription(NightCardSpec card, DisturbanceSection settings)
        {
            string duration = Mathf.Max(1f, settings.EffectHours).ToString("0") + " 小时";
            string slow = "工作效率降低 " + (Mathf.Clamp(settings.SlowWorkPenalty, 0f, 0.6f) * 100f).ToString("0") + "%（" + duration + "）";
            string hungry = "口粮消耗增加 " + (Mathf.Max(0f, settings.ExtraFoodBurn) * 100f).ToString("0") + "%（" + duration + "）";
            string horde = "尸群压力增加 " + (Mathf.Max(0f, settings.BiggerHordeBonus) * 100f).ToString("0") + "%（" + duration + "）";
            switch (card.Kind)
            {
                case NightCard.Leak: return "仓库屋顶漏雨。修补会消耗 6 木材；暂不修补会损失 25 口粮，并使 " + slow + "。";
                case NightCard.Rats: return "鼠群进入粮仓。守到天亮会消耗 8 口粮；放任不管会损失 30 口粮。";
                case NightCard.DampAmmo: return "一批弹药受潮。立即晾晒会使 " + slow + "；封存会损失 20 发弹药。";
                case NightCard.Blackout: return "锅炉熄火。点火会消耗 12 份燃料；继续停炉会使 " + hungry + "。";
                case NightCard.Trader: return "商队只停留到天亮。交易消耗 20 口粮并获得 25 发弹药；拒绝交易消耗 4 口粮作为路费。";
                case NightCard.Static: return "无线电收到不明信号。加派值守会使 " + slow + "；照常休息会使 " + horde + "。";
                case NightCard.Fatigue: return "连续失眠让居民疲惫。减少工作会使 " + slow + "；照常工作会使 " + hungry + "。";
                case NightCard.Visitors: return "三名难民请求入内。本事件不会增加居民：接纳会消耗 25 口粮并获得 2 药品；拒绝会使 " + horde + "。";
                default: return card.Body;
            }
        }

        private static void ResolveCard(NightCardSpec card, bool choseFirst, bool byDefault)
        {
            NightEffect[] effects = choseFirst ? card.A : card.B;
            string failure;
            bool insufficient;
            DisturbancePatches.ApplyEffects(effects, GameBridge.Now, out failure, out insufficient);
            if (failure != null)
            {
                // A confirmed shortfall before any withdrawal must not lock the modal queue.
                if (!byDefault || !insufficient) throw new DecisionPanel.Rejected(failure);
                string message = card.Title + "未结算：" + failure + "已结束本事件。";
                ModPackHud.SetStatus(message, 20f);
                if (!ModPackHud.ShowStatus) DecisionPanel.ShowMessage(message, "夜间事件结束", "知道了", null);
                return;
            }
            if (byDefault) ModPackHud.SetStatus(card.Title + "已按默认处理：" + DescribeEffects(effects, Settings), 12f);
        }

        private static void ShowResolution(NightCardSpec card, bool choseFirst)
        {
            NightEffect[] effects = choseFirst ? card.A : card.B;
            string text = "已选择：" + (choseFirst ? card.OptionA : card.OptionB)
                + "\n实际影响：" + DescribeEffects(effects, Settings);
            ModPackHud.SetStatus(text, 12f);
            if (DecisionPanel.Pending == 0 || !ModPackHud.ShowStatus)
                DecisionPanel.ShowMessage(text, "夜间事件已结算", "知道了", null);
        }

        private static string DescribeEffects(NightEffect[] effects, DisturbanceSection settings)
        {
            var lines = new List<string>();
            if (effects == null) return "无";
            for (int i = 0; i < effects.Length; i++)
            {
                NightEffect effect = effects[i];
                string duration = Mathf.Max(1f, settings.EffectHours).ToString("0") + " 小时";
                switch (effect.Kind)
                {
                    case NightEffectKind.TakeFood: lines.Add("损失 " + effect.Amount.ToString("0") + " 份口粮"); break;
                    case NightEffectKind.TakeWood: lines.Add("消耗 " + effect.Amount.ToString("0") + " 份木材"); break;
                    case NightEffectKind.TakeAmmo: lines.Add("损失 " + effect.Amount.ToString("0") + " 发弹药"); break;
                    case NightEffectKind.TakeFuel: lines.Add("消耗 " + effect.Amount.ToString("0") + " 份燃料"); break;
                    case NightEffectKind.GiveFood: lines.Add("获得 " + effect.Amount.ToString("0") + " 份口粮"); break;
                    case NightEffectKind.GiveAmmo: lines.Add("获得 " + effect.Amount.ToString("0") + " 发弹药"); break;
                    case NightEffectKind.GiveDrugs: lines.Add("获得 " + effect.Amount.ToString("0") + " 份药品"); break;
                    case NightEffectKind.SlowWork:
                        lines.Add("工作效率降低 " + (Mathf.Clamp(settings.SlowWorkPenalty, 0f, 0.6f) * 100f).ToString("0") + "%，持续 " + duration); break;
                    case NightEffectKind.MoreFood:
                        lines.Add("口粮消耗增加 " + (Mathf.Max(0f, settings.ExtraFoodBurn) * 100f).ToString("0") + "%，持续 " + duration); break;
                    case NightEffectKind.BiggerHorde:
                        lines.Add("敌群进攻压力增加 " + (Mathf.Max(0f, settings.BiggerHordeBonus) * 100f).ToString("0") + "%，持续 " + duration); break;
                }
            }
            return lines.Count == 0 ? "无" : string.Join("；", lines.ToArray());
        }
    }

    public static class DisturbancePatches
    {
        private const string HarmonyId = "ifz.modpack.nightevents";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static DisturbanceSection _s;
        private static int _hooks;

        public static bool Applied { get { return _applied; } }
        public static int HookCount { get { return _hooks; } }

        public static void ResetSession()
        {
            DisturbanceDeck.ResetSession();
            DecisionPanel.RemoveByIdPrefix("night_");
        }

        /// <summary>Test seam: host asserts the resolved effects without touching the stockroom.</summary>
        public static Action<NightEffectKind, float> EffectSink;

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled) return 0;
            DisturbanceSection section = cfg.Disturbance;
            if (section == null || !section.Enabled)
            {
                RemoveAll();
                return 0;
            }
            _s = section;
            DisturbanceDeck.Arm(section, GameBridge.Day);

            if (!_applied)
            {
                Type mood = ReflectionUtil.FindType("Gameplay.Mood.MoodController");
                Type laws = ReflectionUtil.FindType("Gameplay.Laws.LawsController");
                Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
                _hooks = 0;
                _hooks += Patch(mood, "GetCurrentWorkersEfficiencyModifier", "EfficiencyPostfix");
                _hooks += Patch(laws, "GetConsumptionModifier", "ConsumptionPostfix");
                _hooks += Patch(spawner, "GetAggroPoints", "AggroPostfix");
                _applied = _hooks > 0;
            }
            ModPackLog.Info("night disturbances armed | hooks=" + _hooks
                            + " every " + section.MinDaysBetween + "-" + section.MaxDaysBetween + " days");
            return _hooks;
        }

        private static int Patch(Type type, string method, string postfix)
        {
            if (type == null) return 0;
            MethodInfo target = type.GetMethod(method,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (target == null) return 0;
            try
            {
                Harmony.Patch(target, null, new HarmonyMethod(
                    typeof(DisturbancePatches).GetMethod(postfix,
                        BindingFlags.Public | BindingFlags.Static)));
                return 1;
            }
            catch (Exception e) { ModPackLog.Warn("night hook skipped: " + method + " " + e.Message); return 0; }
        }

        public static void RemoveAll()
        {
            if (_applied) { Harmony.UnpatchAll(HarmonyId); _applied = false; }
            _hooks = 0;
            DisturbanceDeck.Disarm();
            DecisionPanel.RemoveByIdPrefix("night_");
        }

        /// <summary>Driven by the game-hour tick; a card is pushed into the existing panel queue.</summary>
        public static void Tick()
        {
            if (!_applied || _s == null) return;
            int day = GameBridge.Day;
            int hour = GameBridge.Hour;
            float now = GameBridge.Now;
            if (now <= 0f) return;   // unknown clock: a 0 sample would read as a save rewind
            DisturbanceDeck.Reanchor(now, day);
            float roll = DeterministicRoll(day, 0.371f);
            float schedule = DeterministicRoll(day, 0.713f);
            NightCardSpec card = DisturbanceDeck.OnHour(day, hour, now, roll, schedule);
            if (card == null) return;
            Decision d = DisturbanceDeck.AsDecision(card, day);
            if (d != null) DecisionPanel.Push(d);
        }

        /// <summary>Frame-independent: the same day always draws the same card.</summary>
        public static float DeterministicRoll(int day, float salt)
        {
            float v = (day * 0.6180339887f + salt) % 1f;
            return v < 0f ? v + 1f : v;
        }

        public static int Settle(NightCard kind, bool choseFirst, float now)
        {
            NightCardSpec card = DisturbanceDeck.Spec(kind);
            if (card == null) return 0;
            NightEffect[] effects = choseFirst ? card.A : card.B;
            return ApplyEffects(effects, now);
        }

        /// <summary>Every effect lands on a real consumer. Resource ids stay internal.</summary>
        public static int ApplyEffects(NightEffect[] effects, float now)
        {
            string failure;
            bool insufficient;
            return ApplyEffects(effects, now, out failure, out insufficient);
        }

        internal static bool IsPayment(NightEffectKind kind)
        {
            return kind == NightEffectKind.TakeFood || kind == NightEffectKind.TakeWood
                || kind == NightEffectKind.TakeAmmo || kind == NightEffectKind.TakeFuel;
        }

        private static string ResourceName(NightEffectKind kind)
        {
            switch (kind)
            {
                case NightEffectKind.TakeFood:
                case NightEffectKind.GiveFood: return "口粮";
                case NightEffectKind.TakeWood: return "木材";
                case NightEffectKind.TakeFuel: return "燃料";
                case NightEffectKind.TakeAmmo:
                case NightEffectKind.GiveAmmo: return "弹药";
                case NightEffectKind.GiveDrugs: return "药品";
                default: return "物资";
            }
        }

        internal static int ApplyEffects(NightEffect[] effects, float now, out string failure, out bool insufficient)
        {
            failure = null;
            insufficient = false;
            if (effects == null) return 0;
            DisturbanceSection s = _s;
            int applied = 0;
            // Even a rejected native withdrawal updates consumption and food expiry counters.
            for (int i = 0; i < effects.Length; i++)
            {
                NightEffect payment = effects[i];
                if (!IsPayment(payment.Kind)) continue;
                float required = payment.Amount;
                for (int j = 0; j < i; j++)
                    if (effects[j].Kind == payment.Kind) required += effects[j].Amount;
                float available = GameBridge.ResourceQuantity(ResourceFor(payment.Kind));
                if (available >= required) continue;
                insufficient = available >= 0f;
                string name = ResourceName(payment.Kind);
                failure = insufficient
                    ? "资源不足：需要 " + required.ToString("0.##") + " 份" + name + "，现有 " + available.ToString("0.##") + " 份。未扣除物资。"
                    : "暂时无法读取" + name + "库存，未扣除物资。请稍后重试。";
                ModPackHud.SetStatus(failure, 20f);
                return 0;
            }
            var moved = new List<AppliedResourceEffect>();
            for (int i = 0; i < effects.Length; i++)
            {
                NightEffect e = effects[i];
                string resource = ResourceFor(e.Kind);
                if (resource != null)
                {
                    bool take = IsPayment(e.Kind);
                    bool ok = take ? GameBridge.ConsumeResource(resource, e.Amount)
                                   : GameBridge.AddResource(resource, e.Amount);
                    if (!ok)
                    {
                        ModPackLog.Warn("night effect could not move " + resource);
                        bool refunded = true;
                        for (int j = moved.Count - 1; j >= 0; j--)
                        {
                            AppliedResourceEffect prior = moved[j];
                            bool restored = prior.Took
                                ? GameBridge.AddResource(prior.Resource, prior.Amount)
                                : GameBridge.ConsumeResource(prior.Resource, prior.Amount);
                            if (!restored)
                            {
                                refunded = false;
                                ModPackLog.Warn("night effect rollback failed | " + prior.Resource
                                                + " amount=" + prior.Amount + " after=" + resource);
                            }
                        }
                        ModPackLog.Warn("night event transaction rolled back | failed=" + resource
                                        + " refunded=" + refunded);
                        failure = take ? "未能扣除" + ResourceName(e.Kind) + "。"
                            : ResourceName(e.Kind) + "未能入库，请检查是否容量不足。";
                        if (!refunded) failure += "资源回退未完成，请先核对库存，避免重复支付。";
                        else if (moved.Count > 0) failure += "已退回先前支付的物资。";
                        ModPackHud.SetStatus(failure, 25f);
                        return 0;
                    }
                    else
                    {
                        applied++;
                        moved.Add(new AppliedResourceEffect { Resource = resource, Amount = e.Amount, Took = take });
                    }
                }
            }
            for (int i = 0; i < effects.Length; i++)
            {
                NightEffect e = effects[i];
                if (IsTimed(e.Kind))
                {
                    DisturbanceDeck.MarkTimed(e.Kind, now, s == null ? 12f : s.EffectHours);
                    applied++;
                }
                if (EffectSink != null) EffectSink(e.Kind, e.Amount);
            }
            return applied;
        }

        private struct AppliedResourceEffect
        {
            public string Resource;
            public float Amount;
            public bool Took;
        }

        private static bool IsTimed(NightEffectKind k)
        {
            return k == NightEffectKind.SlowWork || k == NightEffectKind.MoreFood
                   || k == NightEffectKind.BiggerHorde;
        }

        /// <summary>Internal stockroom ids never reach the player's screen.</summary>
        public static string ResourceFor(NightEffectKind k)
        {
            switch (k)
            {
                case NightEffectKind.TakeFood:
                case NightEffectKind.GiveFood: return "res_food_rations";
                case NightEffectKind.TakeWood: return "res_wood";
                case NightEffectKind.TakeAmmo:
                case NightEffectKind.GiveAmmo: return "res_ammo";
                case NightEffectKind.TakeFuel: return "res_fuel";
                case NightEffectKind.GiveDrugs: return "res_drugs";
                default: return null;
            }
        }

        public static void EfficiencyPostfix(ref float __result)
        {
            if (!NetPatches.WorldAuthority || __result <= 0f) return;
            __result *= DisturbanceDeck.EfficiencyFactor(GameBridge.Now);
        }

        public static void ConsumptionPostfix(ref float __result)
        {
            if (!NetPatches.WorldAuthority || __result <= 0f) return;
            __result *= DisturbanceDeck.ConsumptionFactor(GameBridge.Now);
        }

        public static void AggroPostfix(ref float __result)
        {
            if (!NetPatches.WorldAuthority || __result <= 0f) return;
            __result *= DisturbanceDeck.AggroFactor(GameBridge.Now);
        }
    }
}
