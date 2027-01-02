using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>What kind of extra pressure the director wants to inject this hour.</summary>
    public enum RaidDecision
    {
        None = 0,
        NightRaid = 1,
        QuietEscalation = 2
    }

    /// <summary>
    /// Real mechanic layer (not a number tweak). The vanilla game only spawns swarms through
    /// its event system; nothing makes the nights dangerous on their own. ThreatDirector adds
    /// two new rules on top of the game's own hour tick:
    ///
    ///   * NightRaid       - during the configured night window, with a per-hour chance,
    ///                       provided the horde has been quiet for MinHoursBetweenRaids.
    ///   * QuietEscalation - if nothing has spawned for QuietHoursBeforeForcedRaid, force a
    ///                       wave at any hour so the map can never become permanently safe.
    ///
    /// All state lives in static fields and the decision function is pure apart from that
    /// state, so it is unit-testable without Unity.
    /// </summary>
    public static class ThreatDirector
    {
        public static GameplaySection Settings;
        public static bool Armed;

        private static float _lastSpawnTime = -1f;
        private static float _lastRaidTime = -1f;
        private static int _nightRaids;
        private static int _forcedRaids;
        private static float _suppressUntil = -1f;
        /// <summary>
        /// 本局开头多少游戏小时不主动来夜袭。原版和 mod 都会在第一天就压上来，
        /// 而玩家连墙都没修完——「难度过高」有一半是这个体感。两天足够立起第一道防线。
        /// </summary>
        private const float GraceHours = 48f;

        public static int NightRaids { get { return _nightRaids; } }
        public static int ForcedRaids { get { return _forcedRaids; } }
        internal static float SuppressedUntil { get { return _suppressUntil > 0f ? _suppressUntil : 0f; } }

        public static void Reset()
        {
            _lastSpawnTime = -1f;
            _lastRaidTime = -1f;
            _nightRaids = 0;
            _forcedRaids = 0;
            _suppressUntil = -1f;
        }

        /// <summary>Successful defence / a reprieve card buys real quiet game hours.</summary>
        public static void Suppress(float now, float seconds)
        {
            if (seconds <= 0f) return;
            float until = now + seconds;
            if (until > _suppressUntil) _suppressUntil = until;
        }

        public static bool IsSuppressed(float now)
        {
            return _suppressUntil > 0f && now < _suppressUntil;
        }

        public static void Arm(GameplaySection settings)
        {
            Settings = settings;
            Armed = settings != null && settings.Enabled;
            Reset();
        }

        /// <summary>Called whenever any swarm is created (ours or the game's own).</summary>
        public static void OnSwarmSpawned(float now)
        {
            _lastSpawnTime = now;
            _lastRaidTime = now;
        }

        public static bool IsNight(int hour, int start, int end)
        {
            if (start == end) return false;
            if (start < end) return hour >= start && hour < end;
            return hour >= start || hour < end;   // window wraps past midnight
        }

        /// <summary>
        /// Pure decision function. <paramref name="roll"/> is supplied by the caller so the
        /// chance check can be driven deterministically in tests.
        /// </summary>
        public static RaidDecision Evaluate(float now, int hour, float hourSeconds, float roll)
        {
            GameplaySection cfg = Settings;
            if (!Armed || cfg == null || !cfg.Enabled) return RaidDecision.None;
            if (hourSeconds <= 0f) return RaidDecision.None;

            // F-008: loading an older save resets GameplayTime to 0. Re-anchor BEFORE any
            // absolute-time comparison, otherwise the negative deltas and a stale reprieve
            // from the old timeline freeze the director for the rest of the session.
            if (_lastSpawnTime >= 0f && (now < _lastSpawnTime || now < _lastRaidTime))
            {
                _lastSpawnTime = now;
                _lastRaidTime = now;
                _suppressUntil = -1f;
                return RaidDecision.None;
            }

            // A reprieve (event card or a repelled horde) stops all organized attacks.
            if (IsSuppressed(now)) return RaidDecision.None;

            // First tick after arming only establishes the baseline; never raid immediately.
            if (_lastSpawnTime < 0f)
            {
                _lastSpawnTime = now;
                _lastRaidTime = now;
                return RaidDecision.None;
            }

            // Day survives saving; GameplayTime starts at zero on every native load.
            // Only a colony still in its first two days can receive opening protection.
            if (GameBridge.Day <= GraceHours / 24f && now < hourSeconds * GraceHours)
                return RaidDecision.None;

            float sinceSpawn = now - _lastSpawnTime;
            if (cfg.QuietEscalation && sinceSpawn >= cfg.QuietHoursBeforeForcedRaid * hourSeconds)
                return RaidDecision.QuietEscalation;

            if (cfg.NightRaids && IsNight(hour, cfg.NightStartHour, cfg.NightEndHour))
            {
                float sinceRaid = now - _lastRaidTime;
                // Gunfire is loud: heat from the noise layer raises the nightly chance.
                float chance = cfg.RaidChancePerHour + NoiseHeat.RaidChanceBonus;
                if (chance > 1f) chance = 1f;
                if (sinceRaid >= cfg.MinHoursBetweenRaids * hourSeconds && roll <= chance)
                    return RaidDecision.NightRaid;
            }
            return RaidDecision.None;
        }

        public static void Commit(RaidDecision decision)
        {
            if (decision == RaidDecision.NightRaid) _nightRaids++;
            else if (decision == RaidDecision.QuietEscalation) _forcedRaids++;
        }
    }

    /// <summary>
    /// Harmony wiring for the mechanic layer. Targets are resolved by name at runtime, so the
    /// plugin keeps only a compile-time dependency on Harmony, never on the game assemblies.
    /// </summary>
    public static class GameplayPatches
    {
        private const string HarmonyId = "ifz.modpack.gameplay";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;

        private static Type _timeType;
        private static PropertyInfo _pHourInt;
        private static PropertyInfo _pNow;
        private static PropertyInfo _pHourSeconds;
        private static PropertyInfo _pIsPaused;
        private static PropertyInfo _pDay;
        private static MethodInfo _spawnMethod;
        private static object _spawner;

        public static bool Applied { get { return _applied; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            GameplaySection section = cfg.Gameplay;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("gameplay mechanics disabled by config");
                return 0;
            }

            _timeType = ReflectionUtil.FindType("Controllers.Time.TimeController");
            Type spawnerType = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
            if (_timeType == null || spawnerType == null)
            {
                ModPackLog.Warn("gameplay mechanics skipped: TimeController or SwarmSpawner not found");
                return 0;
            }

            _pHourInt = _timeType.GetProperty("HourInt", BindingFlags.Public | BindingFlags.Static);
            _pNow = _timeType.GetProperty("GameplayTime", BindingFlags.Public | BindingFlags.Static);
            _pHourSeconds = _timeType.GetProperty("HourLengthInGts", BindingFlags.Public | BindingFlags.Static);
            _pIsPaused = _timeType.GetProperty("IsPaused", BindingFlags.Public | BindingFlags.Static);
            _pDay = _timeType.GetProperty("Day", BindingFlags.Public | BindingFlags.Static);
            _spawnMethod = ReflectionUtil.FindMethod(spawnerType, "SpawnSwarm");
            MethodInfo onHour = ReflectionUtil.FindMethod(spawnerType, "OnHourChanged");

            if (_spawnMethod == null || onHour == null || _pNow == null || _pHourInt == null)
            {
                ModPackLog.Warn("gameplay mechanics skipped: SpawnSwarm/OnHourChanged/props missing");
                return 0;
            }

            ThreatDirector.Arm(section);
            MethodInfo postfix = typeof(GameplayPatches).GetMethod(
                "HourChangedPostfix", BindingFlags.Public | BindingFlags.Static);
            MethodInfo prefix = typeof(GameplayPatches).GetMethod(
                "SwarmSpawnedPrefix", BindingFlags.Public | BindingFlags.Static);
            Harmony.Patch(onHour, null, new HarmonyMethod(postfix));
            Harmony.Patch(_spawnMethod, new HarmonyMethod(prefix), null);

            _applied = true;
            ModPackLog.Info("gameplay mechanics armed: nightRaids=" + section.NightRaids
                            + " (" + section.NightStartHour + "h-" + section.NightEndHour
                            + "h, chance " + section.RaidChancePerHour.ToString("0.00")
                            + "/h) quietEscalation=" + section.QuietEscalation
                            + " (" + section.QuietHoursBeforeForcedRaid + "h)");
            return 2;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("gameplay unpatch failed: " + e.Message); }
            ThreatDirector.Armed = false;
            _applied = false;
            ResetSession();
        }

        public static void ResetSession()
        {
            ThreatDirector.Reset();
            _spawner = null;
        }

        /// <summary>Prefix on SpawnSwarm: remember when the horde last moved (and who owns it).</summary>
        public static void SwarmSpawnedPrefix(object __instance)
        {
            if (__instance != null) _spawner = __instance;
            if (!_applied) return;
            ThreatDirector.OnSwarmSpawned(Now());
        }

        /// <summary>
        /// Forces one wave through the game's own spawner. Used by the event director's
        /// "herd surge" card; returns false when the spawner is not ready yet.
        /// </summary>
        public static bool SpawnSwarmNow()
        {
            if (!_applied || _spawnMethod == null || _spawner == null) return false;
            try
            {
                _spawnMethod.Invoke(_spawner, new object[] { null });
                ThreatDirector.OnSwarmSpawned(Now());
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("forced swarm failed: " + e.Message);
                return false;
            }
        }

        /// <summary>Postfix on SwarmSpawner.OnHourChanged: the actual new mechanic.</summary>
        public static void HourChangedPostfix(object __instance)
        {
            if (!_applied || !NetPatches.WorldAuthority || __instance == null) return;
            try
            {
                _spawner = __instance;
                if (IsPaused()) return;
                float now = Now();
                int hour = HourInt();
                float hourSeconds = HourSeconds();
                RaidDecision decision = ThreatDirector.Evaluate(now, hour, hourSeconds, UnityEngine.Random.value);
                if (decision == RaidDecision.None) return;

                // Cleared ground can call off a night raid, never the forced daytime wave:
                // QuietEscalation exists so the map can never become permanently safe.
                if (decision == RaidDecision.NightRaid && SecurityPatches.TryAbsorbRaid()) return;

                _spawnMethod.Invoke(__instance, new object[] { null });
                ThreatDirector.OnSwarmSpawned(now);
                ThreatDirector.Commit(decision);
                SecurityPatches.NotifyBreach();
                ModPackLog.Info("raid triggered [" + (decision == RaidDecision.NightRaid ? "night" : "quiet")
                                + "] day " + Day() + " hour " + hour
                                + " | nightRaids=" + ThreatDirector.NightRaids
                                + " forcedRaids=" + ThreatDirector.ForcedRaids);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("raid trigger failed: " + e.Message);
            }
        }

        private static float Now()
        {
            try { return Convert.ToSingle(_pNow.GetValue(null, null)); }
            catch (Exception) { return 0f; }
        }

        private static int HourInt()
        {
            try { return Convert.ToInt32(_pHourInt.GetValue(null, null)); }
            catch (Exception) { return 0; }
        }

        private static float HourSeconds()
        {
            try { return _pHourSeconds == null ? 0f : Convert.ToSingle(_pHourSeconds.GetValue(null, null)); }
            catch (Exception) { return 0f; }
        }

        private static bool IsPaused()
        {
            try { return _pIsPaused != null && (bool)_pIsPaused.GetValue(null, null); }
            catch (Exception) { return false; }
        }

        private static int Day()
        {
            try { return _pDay == null ? 0 : Convert.ToInt32(_pDay.GetValue(null, null)); }
            catch (Exception) { return 0; }
        }
    }
}
