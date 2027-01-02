using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    public enum ColonyEventType
    {
        None = 0,
        SupplyDrop = 1,
        HerdSurge = 2,
        Outbreak = 3,
        Reprieve = 4,
        ColdSnap = 5
    }

    /// <summary>
    /// A colony-scale event deck. Vanilla pressure is one-directional (the horde grows, you
    /// shoot it); nothing ever happens *to* the settlement on a schedule. Every few days this
    /// director draws one card and resolves it with real effects: an airdrop of food and drugs,
    /// an extra wave, a bite outbreak among civilians, a cold snap that slows work and raises
    /// consumption, or a reprieve that buys the player a quiet window. Every card changes what
    /// the next few days feel like, and the player can see it in the log.
    /// </summary>
    [Serializable]
    public class EventSection
    {
        public bool Enabled = true;
        public int MinDaysBetweenEvents = 2;
        public int MaxDaysBetweenEvents = 4;
        public int EventHour = 9;

        public float SupplyDropWeight = 1.0f;
        public float HerdSurgeWeight = 1.2f;
        public float OutbreakWeight = 0.7f;
        public float ReprieveWeight = 0.9f;
        public float ColdSnapWeight = 0.7f;

        public float SupplyFoodAmount = 60f;
        public float SupplyDrugsAmount = 4f;
        public int OutbreakVictims = 2;
        public float OutbreakSeverity = 0.35f;
        public float ColdSnapHours = 12f;
        public float ColdEfficiencyPenalty = 0.12f;
        public float ColdConsumptionBonus = 0.15f;
        public int ReprieveHours = 10;
        public int ReprieveAfterDefenceHours = 2;
    }

    public static class EventMath
    {
        /// <summary>Weighted pick over the five cards; <paramref name="roll"/> is [0,1).</summary>
        public static ColonyEventType Choose(float supply, float herd, float outbreak,
                                             float reprieve, float cold, float roll)
        {
            float[] weights = { supply, herd, outbreak, reprieve, cold };
            ColonyEventType[] types =
            {
                ColonyEventType.SupplyDrop, ColonyEventType.HerdSurge, ColonyEventType.Outbreak,
                ColonyEventType.Reprieve, ColonyEventType.ColdSnap
            };
            float total = 0f;
            for (int i = 0; i < weights.Length; i++) if (weights[i] > 0f) total += weights[i];
            if (total <= 0f) return ColonyEventType.None;
            if (roll < 0f) roll = 0f;
            if (roll >= 1f) roll = 0.999999f;
            float target = roll * total;
            float acc = 0f;
            for (int i = 0; i < weights.Length; i++)
            {
                if (weights[i] <= 0f) continue;
                acc += weights[i];
                if (target < acc) return types[i];
            }
            return ColonyEventType.None;
        }

        public static int NextDelayDays(int min, int max, float roll)
        {
            if (min < 1) min = 1;
            if (max < min) max = min;
            if (roll < 0f) roll = 0f;
            if (roll >= 1f) roll = 0.999999f;
            return min + (int)(roll * (max - min + 1));
        }
    }

    public static class ColonyEventDirector
    {
        public static EventSection Settings { get; private set; }
        public static bool Armed { get; private set; }

        public static int NextEventDay { get; private set; }
        public static ColonyEventType LastEvent { get; private set; }
        public static float ColdUntil { get; private set; }

        private static readonly int[] Counts = new int[6];
        private static int _totalEvents;

        public static int TotalEvents { get { return _totalEvents; } }
        public static int CountOf(ColonyEventType type) { return Counts[(int)type]; }

        public static void ResetSession()
        {
            LastEvent = ColonyEventType.None;
            ColdUntil = 0f;
            _totalEvents = 0;
            Array.Clear(Counts, 0, Counts.Length);
            // The old world's day can still be visible during SaveHandler.Init.
            // The first hour callback schedules against the new world's actual day.
            NextEventDay = 0;
        }

        public static void Arm(EventSection settings, int today)
        {
            Settings = settings;
            Armed = settings != null && settings.Enabled;
            ResetSession();
            NextEventDay = Armed
                ? today + EventMath.NextDelayDays(settings.MinDaysBetweenEvents,
                                                  settings.MaxDaysBetweenEvents, 0.5f)
                : 0;
        }

        public static void Disarm()
        {
            Armed = false;
            Settings = null;
            NextEventDay = 0;
            ColdUntil = 0f;
        }

        /// <summary>Called on every game-hour tick. Returns the card to resolve, or None.</summary>
        public static ColonyEventType OnHour(int day, int hour, float now, float roll, float scheduleRoll)
        {
            EventSection s = Settings;
            if (!Armed || s == null || !s.Enabled) return ColonyEventType.None;
            if (NextEventDay <= 0) NextEventDay = day + Mathf.Max(1, s.MinDaysBetweenEvents);
            if (day < NextEventDay || hour != s.EventHour) return ColonyEventType.None;

            float outbreakWeight = InfectionPatches.Applied ? s.OutbreakWeight : 0f;
            ColonyEventType type = EventMath.Choose(s.SupplyDropWeight, s.HerdSurgeWeight,
                outbreakWeight, s.ReprieveWeight, s.ColdSnapWeight, roll);
            if (type == ColonyEventType.None)
            {
                NextEventDay = day + Mathf.Max(1, s.MinDaysBetweenEvents);
                return ColonyEventType.None;
            }

            LastEvent = type;
            Counts[(int)type]++;
            _totalEvents++;
            NextEventDay = day + EventMath.NextDelayDays(s.MinDaysBetweenEvents,
                                                         s.MaxDaysBetweenEvents,
                                                         scheduleRoll);
            if (type == ColonyEventType.ColdSnap)
                ColdUntil = now + Mathf.Max(1f, s.ColdSnapHours) * GameBridge.HourSeconds;
            return type;
        }

        public static bool ColdActive(float now)
        {
            return Armed && ColdUntil > 0f && now < ColdUntil;
        }

        public static float ColdEfficiencyFactor(float now)
        {
            EventSection s = Settings;
            if (s == null || !ColdActive(now)) return 1f;
            float penalty = Mathf.Clamp(s.ColdEfficiencyPenalty, 0f, 0.9f);
            return 1f - penalty;
        }

        public static float ColdConsumptionFactor(float now)
        {
            EventSection s = Settings;
            if (s == null || !ColdActive(now)) return 1f;
            return 1f + Mathf.Max(0f, s.ColdConsumptionBonus);
        }

        /// <summary>Successful defence buys quiet hours; used by the swarm-destroyed hook.</summary>
        public static void OnDefenceSuccess(float now)
        {
            EventSection s = Settings;
            if (!Armed || s == null) return;
            int hours = Mathf.Max(1, s.ReprieveAfterDefenceHours);
            ThreatDirector.Suppress(now, hours * GameBridge.HourSeconds);
            NoiseHeat.Reset();
            GameplayPresentation.RecordEvent(null, "防守成功", "额外夜袭与静默催生暂缓 " + hours
                + " 游戏小时，噪声热度已清零。", ThreatDirector.SuppressedUntil);
            ModPackLog.Info("horde repelled: " + hours + "h of relative quiet, noise heat cleared");
        }

        public static string StatsLine()
        {
            return "events | total=" + _totalEvents
                   + " supply=" + CountOf(ColonyEventType.SupplyDrop)
                   + " surge=" + CountOf(ColonyEventType.HerdSurge)
                   + " outbreak=" + CountOf(ColonyEventType.Outbreak)
                   + " reprieve=" + CountOf(ColonyEventType.Reprieve)
                   + " cold=" + CountOf(ColonyEventType.ColdSnap)
                   + " nextDay=" + NextEventDay;
        }
    }

    public static class ColonyEventPatches
    {
        private const string HarmonyId = "ifz.modpack.events";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static EventSection _s;

        public static bool Applied { get { return _applied; } }

        public static void ResetSession()
        {
            ColonyEventDirector.ResetSession();
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            EventSection section = cfg.Events;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("event director disabled by config");
                return 0;
            }

            Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
            MethodInfo onHour = spawner == null ? null : ReflectionUtil.FindMethod(spawner, "OnHourChanged");
            if (onHour == null)
            {
                ModPackLog.Warn("event director skipped: SwarmSpawner.OnHourChanged not found");
                return 0;
            }

            _s = section;
            ColonyEventDirector.Arm(section, GameBridge.Day);
            int applied = 0;
            Harmony.Patch(onHour, null, new HarmonyMethod(
                typeof(ColonyEventPatches).GetMethod("HourPostfix",
                    BindingFlags.Public | BindingFlags.Static)));
            applied++;

            Type laws = ReflectionUtil.FindType("Gameplay.Laws.LawsController");
            Type mood = ReflectionUtil.FindType("Gameplay.Mood.MoodController");
            MethodInfo consumption = laws == null ? null
                : laws.GetMethod("GetConsumptionModifier", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo efficiency = mood == null ? null
                : mood.GetMethod("GetCurrentWorkersEfficiencyModifier",
                                 BindingFlags.Public | BindingFlags.Instance);
            if (consumption != null)
            {
                Harmony.Patch(consumption, null, new HarmonyMethod(
                    typeof(ColonyEventPatches).GetMethod("ColdConsumptionPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }
            if (efficiency != null)
            {
                Harmony.Patch(efficiency, null, new HarmonyMethod(
                    typeof(ColonyEventPatches).GetMethod("ColdEfficiencyPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            MethodInfo destroyed = spawner.GetMethod("OnSwarmDestroyed",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (destroyed != null)
            {
                Harmony.Patch(destroyed, null, new HarmonyMethod(
                    typeof(ColonyEventPatches).GetMethod("SwarmDestroyedPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // Capture the citizens controller from its own accessor: the outbreak card needs the
            // civilian list even before the first fight happens.
            Type citizens = ReflectionUtil.FindType("Controllers.CharacterLogic.CitizensController");
            MethodInfo list = null;
            if (citizens != null)
            {
                PropertyInfo p = citizens.GetProperty("Citizens",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) list = p.GetGetMethod();
            }
            if (list != null)
            {
                Harmony.Patch(list, null, new HarmonyMethod(
                    typeof(ColonyEventPatches).GetMethod("CaptureCitizensPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("event director armed: hooks=" + applied
                            + " every " + section.MinDaysBetweenEvents + "-" + section.MaxDaysBetweenEvents
                            + "d at " + section.EventHour + "h | first on day "
                            + ColonyEventDirector.NextEventDay);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("event director unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            ColonyEventDirector.Disarm();
        }

        /// <summary>Hourly draw. Fires at most one card per hour and never twice the same day.</summary>
        public static void HourPostfix()
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return;
            if (GameBridge.Paused) return;
            try
            {
                float now = GameBridge.Now;
                if (now <= 0f) return;   // unknown clock: effect windows would anchor at 0
                ColonyEventType type = ColonyEventDirector.OnHour(
                    GameBridge.Day, GameBridge.Hour, now, UnityEngine.Random.value,
                    UnityEngine.Random.value);
                if (type == ColonyEventType.None) return;
                Resolve(type, now);
            }
            catch (Exception e) { ModPackLog.Warn("event director hour hook: " + e.Message); }
        }

        private static void Resolve(ColonyEventType type, float now)
        {
            EventSection s = _s;
            switch (type)
            {
                case ColonyEventType.SupplyDrop:
                {
                    bool food = GameBridge.AddResource("res_food_rations", s.SupplyFoodAmount);
                    bool drugs = GameBridge.AddResource("res_drugs", s.SupplyDrugsAmount);
                    ModPackLog.Info("event [supply drop] day " + GameBridge.Day + ": +"
                                    + (food ? s.SupplyFoodAmount.ToString("0") + " rations" : "rations(unavailable)")
                                    + " +" + (drugs ? s.SupplyDrugsAmount.ToString("0") + " drugs" : "drugs(unavailable)"));
                    GameplayPresentation.RecordEvent(GameplayColonies.HostOwner, "补给空投",
                        (food ? "口粮补给 " + s.SupplyFoodAmount.ToString("0.##") : "口粮未能入库") + "；"
                        + (drugs ? "药品补给 " + s.SupplyDrugsAmount.ToString("0.##") : "药品未能入库") + "。", 0f);
                    break;
                }
                case ColonyEventType.HerdSurge:
                {
                    bool spawned = GameplayPatches.SpawnSwarmNow();
                    ModPackLog.Info("event [herd surge] day " + GameBridge.Day + ": "
                                    + (spawned ? "a wave is moving in" : "spawn unavailable"));
                    GameplayPresentation.RecordEvent(null, "尸潮异动", spawned ? "已生成一波额外尸潮。" : "本次未生成尸潮，生成通道不可用。", 0f);
                    break;
                }
                case ColonyEventType.Outbreak:
                {
                    int infected = StartOutbreak(s.OutbreakVictims, s.OutbreakSeverity, now);
                    ModPackLog.Info("event [outbreak] day " + GameBridge.Day + ": "
                                    + infected + " civilian(s) infected");
                    GameplayPresentation.RecordEvent(null, "感染暴发", "本次新增 " + infected + " 名居民感染。治疗与严重度可在人物条目查看。", 0f);
                    break;
                }
                case ColonyEventType.Reprieve:
                {
                    ThreatDirector.Suppress(now, Mathf.Max(1, s.ReprieveHours) * GameBridge.HourSeconds);
                    NoiseHeat.Reset();
                    ModPackLog.Info("event [reprieve] day " + GameBridge.Day + ": "
                                    + s.ReprieveHours + "h without organized attacks");
                    GameplayPresentation.RecordEvent(null, "喘息期", "额外夜袭与静默催生暂缓 " + Mathf.Max(1, s.ReprieveHours)
                        + " 游戏小时，噪声热度已清零。", ThreatDirector.SuppressedUntil);
                    break;
                }
                case ColonyEventType.ColdSnap:
                    ModPackLog.Info("event [cold snap] day " + GameBridge.Day + ": "
                                    + s.ColdSnapHours + "h of cold, work -"
                                    + (s.ColdEfficiencyPenalty * 100f).ToString("0") + "%, food +"
                                    + (s.ColdConsumptionBonus * 100f).ToString("0") + "%");
                    GameplayPresentation.RecordEvent(null, "寒潮", "工作效率系数 "
                        + (ColonyEventDirector.ColdEfficiencyFactor(now) * 100f).ToString("0.#")
                        + "%，食物消耗系数 " + (ColonyEventDirector.ColdConsumptionFactor(now) * 100f).ToString("0.#")
                        + "%。", ColonyEventDirector.ColdUntil);
                    break;
            }
        }

        private static int StartOutbreak(int victims, float severity, float now)
        {
            List<object> citizens = GameBridge.PlayerCitizens();
            if (citizens.Count == 0 || victims <= 0) return 0;
            int count = 0;
            float hour = GameBridge.HourSeconds;
            for (int i = 0; i < victims && citizens.Count > 0; i++)
            {
                int index = (int)(UnityEngine.Random.value * citizens.Count);
                if (index < 0) index = 0;
                if (index >= citizens.Count) index = citizens.Count - 1;
                object victim = citizens[index];
                citizens.RemoveAt(index);
                object health = GameBridge.HealthOf(victim);
                if (health == null) continue;
                if (InfectionControl.Infect(health, victim, severity, now,
                                            0f, hour, InfectionPatches.Settings))
                    count++;
            }
            return count;
        }

        /// <summary>Cold snap raises food burn while it lasts.</summary>
        public static void ColdConsumptionPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            float factor = ColonyEventDirector.ColdConsumptionFactor(GameBridge.Now);
            if (factor <= 1.0001f) return;
            __result *= factor;
        }

        /// <summary>Cold snap slows all outdoor work through the colony-wide efficiency number.</summary>
        public static void ColdEfficiencyPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            float factor = ColonyEventDirector.ColdEfficiencyFactor(GameBridge.Now);
            if (factor >= 0.9999f) return;
            __result *= factor;
        }

        public static void SwarmDestroyedPostfix()
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return;
            float now = GameBridge.Now;
            if (now <= 0f) return;   // unknown clock: the reprieve window would anchor at 0 and be lost
            try { ColonyEventDirector.OnDefenceSuccess(now); }
            catch (Exception e) { ModPackLog.VerboseInfo("defence reprieve: " + e.Message); }
        }

        public static void CaptureCitizensPostfix(object __instance)
        {
            if (__instance != null) GameBridge.CaptureCitizens(__instance);
        }
    }
}
