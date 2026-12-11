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
                OptionB = "先睡，明早再说（口粮要糟蹋一批）",
                A = new[] { new NightEffect(NightEffectKind.TakeWood, 6f) },
                B = new[] { new NightEffect(NightEffectKind.TakeFood, 25f),
                            new NightEffect(NightEffectKind.SlowWork, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Rats, Title = "仓里闹鼠",
                Body = "守夜的人听见粮袋后面有动静，脚印一直通到墙根。",
                OptionA = "派两个人守到天亮（耗 8 份口粮）",
                OptionB = "不管，少翻一批",
                A = new[] { new NightEffect(NightEffectKind.TakeFood, 8f) },
                B = new[] { new NightEffect(NightEffectKind.TakeFood, 30f) } },
            new NightCardSpec {
                Kind = NightCard.DampAmmo, Title = "弹药返潮",
                Body = "靠墙那几箱子弹摸着发凉，得摊开晾一晾。",
                OptionA = "腾人手去晾（今天干活慢些）",
                OptionB = "先封回去（怕是要废一批）",
                A = new[] { new NightEffect(NightEffectKind.SlowWork, 1f) },
                B = new[] { new NightEffect(NightEffectKind.TakeAmmo, 20f) } },
            new NightCardSpec {
                Kind = NightCard.Blackout, Title = "锅炉熄了",
                Body = "半夜火灭了，楼里开始返潮。要现在生火，还是熬到天亮。",
                OptionA = "立刻生火（烧掉 12 份燃料）",
                OptionB = "熬到天亮（今晚大家得多吃些）",
                A = new[] { new NightEffect(NightEffectKind.TakeFuel, 12f) },
                B = new[] { new NightEffect(NightEffectKind.MoreFood, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Trader, Title = "门口来了辆车",
                Body = "一支路过的车队愿意换点东西，只停到天亮。",
                OptionA = "拿 20 份口粮换 25 发子弹",
                OptionB = "送 4 份口粮作路费，放他们走",
                A = new[] { new NightEffect(NightEffectKind.TakeFood, 20f),
                            new NightEffect(NightEffectKind.GiveAmmo, 25f) },
                B = new[] { new NightEffect(NightEffectKind.TakeFood, 4f) } },
            new NightCardSpec {
                Kind = NightCard.Static, Title = "电台里全是杂音",
                Body = "值夜班说频段不对劲，像有什么东西在往外挪。",
                OptionA = "加一班岗，盯到天亮（今天干活慢些）",
                OptionB = "照常休息（今晚怕是不太平）",
                A = new[] { new NightEffect(NightEffectKind.SlowWork, 1f) },
                B = new[] { new NightEffect(NightEffectKind.BiggerHorde, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Fatigue, Title = "都熬累了",
                Body = "连着几夜没睡好，上工的人动作都慢了半拍。",
                OptionA = "放半天假，缓一缓",
                OptionB = "照常上工，多开一顿饭",
                A = new[] { new NightEffect(NightEffectKind.SlowWork, 1f) },
                B = new[] { new NightEffect(NightEffectKind.MoreFood, 1f) } },
            new NightCardSpec {
                Kind = NightCard.Visitors, Title = "有人在敲门",
                Body = "三个逃难的人站在门外，最小的那个走不动了。",
                OptionA = "收留他们（拿 25 份口粮，换回 2 份药）",
                OptionB = "不开门",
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
                Body = card.Body,
                ExpiresOnDay = day + Mathf.Max(1, s.AnswerDays),
                Hint = "默认：" + card.OptionB + "。"
            };
            d.Options.Add(new DecisionOption
            {
                Label = card.OptionA,
                Resolve = delegate { DisturbancePatches.Settle(card.Kind, true, GameBridge.Now); }
            });
            d.Options.Add(new DecisionOption
            {
                Label = card.OptionB,
                Resolve = delegate { DisturbancePatches.Settle(card.Kind, false, GameBridge.Now); }
            });
            d.OnExpire = delegate { DisturbancePatches.Settle(card.Kind, false, GameBridge.Now); };
            return d;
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
            if (effects == null) return 0;
            DisturbanceSection s = _s;
            int applied = 0;
            bool shortfall = false;
            bool incomingShortfall = false;
            var moved = new List<AppliedResourceEffect>();
            for (int i = 0; i < effects.Length; i++)
            {
                NightEffect e = effects[i];
                string resource = ResourceFor(e.Kind);
                if (resource != null)
                {
                    bool take = e.Kind == NightEffectKind.TakeFood || e.Kind == NightEffectKind.TakeWood
                                || e.Kind == NightEffectKind.TakeAmmo || e.Kind == NightEffectKind.TakeFuel;
                    bool ok = take ? GameBridge.ConsumeResource(resource, e.Amount)
                                   : GameBridge.AddResource(resource, e.Amount);
                    if (!ok)
                    {
                        if (take) shortfall = true;
                        else incomingShortfall = true;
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
                        ModPackHud.SetStatus(refunded
                            ? ((shortfall || incomingShortfall)
                                ? (incomingShortfall ? "库存容量不足，本次交换没做成，已退回先前支付。"
                                                      : "手里东西不够，本次交换没做成，已退回先前支付。")
                                         : "资源没能完整结算，已撤销本次交换。")
                            : "事件结算失败且资源回退未完成，请检查库存与日志。", 25f);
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
