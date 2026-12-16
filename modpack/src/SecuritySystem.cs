using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Territory pacification. Vanilla treats clearing a lair as a one-off mood bonus: the map
    /// keeps spawning the same hordes next to your walls forever. Here every cleared infected or
    /// bandit lair buys a lasting "security rating" for the colony that (a) shrinks incoming
    /// hordes, (b) raises colony-wide work efficiency, and (c) can outright call off a night raid.
    /// The rating decays every day, so cleared ground has to be held, and a raid that lands
    /// erodes it - stopping to clear and then hiding behind the wall costs you the bonus.
    /// </summary>
    [Serializable]
    public class SecuritySection
    {
        public bool Enabled = true;
        public float PerLairCleared = 0.18f;    // rating gained per lair
        public float SecurityCap = 1f;
        public float DecayPerDay = 0.05f;       // cleared ground goes stale
        public float RaidBreachPenalty = 0.12f; // a horde that reaches you costs rating
        public float MaxAggroReduction = 0.45f; // up to -45% horde size at full rating
        public float MaxEfficiencyBonus = 0.12f;// up to +12% work speed at full rating
        public float RaidCallOffChance = 0.35f; // at full rating, night raids may be called off
        public float RaidCallOffCost = 0.25f;   // rating spent when a raid is called off
    }

    public static class SecurityMath
    {
        public static float Saturate(float value, float cap)
        {
            float top = cap > 0f ? cap : 1f;
            if (value < 0f) return 0f;
            return value > top ? top : value;
        }

        public static float Ratio(float security, SecuritySection s)
        {
            if (s == null) return 0f;
            float cap = s.SecurityCap > 0f ? s.SecurityCap : 1f;
            float v = security < 0f ? 0f : (security > cap ? cap : security);
            return cap > 0f ? v / cap : 0f;
        }

        public static float AfterClear(float security, SecuritySection s)
        {
            if (s == null) return security;
            return Saturate(security + s.PerLairCleared, s.SecurityCap);
        }

        public static float AfterBreach(float security, SecuritySection s)
        {
            if (s == null) return security;
            return Saturate(security - s.RaidBreachPenalty, s.SecurityCap);
        }

        public static float AfterDecay(float security, float days, SecuritySection s)
        {
            if (s == null || days <= 0f) return security;
            return Saturate(security - s.DecayPerDay * days, s.SecurityCap);
        }

        /// <summary>Multiplier applied to horde size: 1.0 when nothing is cleared.</summary>
        public static float AggroMultiplier(float security, SecuritySection s)
        {
            if (s == null) return 1f;
            float m = 1f - Ratio(security, s) * s.MaxAggroReduction;
            return m < 0.5f ? 0.5f : m;
        }

        /// <summary>Multiplier applied to the colony's aggregate work efficiency.</summary>
        public static float EfficiencyMultiplier(float security, SecuritySection s)
        {
            if (s == null) return 1f;
            return 1f + Ratio(security, s) * s.MaxEfficiencyBonus;
        }

        /// <summary>Chance that a raid never reaches the wall, scaled by the rating.</summary>
        public static float CallOffChance(float security, SecuritySection s)
        {
            if (s == null) return 0f;
            float c = Ratio(security, s) * s.RaidCallOffChance;
            return c < 0f ? 0f : (c > 1f ? 1f : c);
        }
    }

    /// <summary>Colony-wide security ledger. Single instance, reset on reload/uninstall.</summary>
    public static class SecurityControl
    {
        private static float _security;
        private static int _lairs;
        private static int _breaches;
        private static int _calledOff;
        private static int _lastDecayDay = -1;

        public static float Security { get { return _security; } }
        public static int LairsCleared { get { return _lairs; } }
        public static int Breaches { get { return _breaches; } }
        public static int RaidsCalledOff { get { return _calledOff; } }

        public static void Reset()
        {
            _security = 0f;
            _lairs = 0;
            _breaches = 0;
            _calledOff = 0;
            _lastDecayDay = -1;
        }

        internal static SecurityProgress Capture()
        {
            return new SecurityProgress { Rating = _security, LairsCleared = _lairs,
                Breaches = _breaches, RaidsCalledOff = _calledOff, LastDecayDay = _lastDecayDay };
        }

        internal static void Restore(SecurityProgress progress, int day, SecuritySection settings)
        {
            Reset();
            if (progress == null) return;
            _security = SecurityMath.Saturate(progress.Rating, settings.SecurityCap);
            _lairs = progress.LairsCleared; _breaches = progress.Breaches; _calledOff = progress.RaidsCalledOff;
            _lastDecayDay = progress.LastDecayDay;
            DecayToDay(day, settings);
        }

        /// <summary>Seed the rating from a save's already-cleared lairs (called on first tick).</summary>
        public static void SeedFromCleared(int cleared, SecuritySection s)
        {
            if (s == null || cleared <= 0) return;
            _security = SecurityMath.Saturate(cleared * s.PerLairCleared, s.SecurityCap);
        }

        public static float OnLairCleared(SecuritySection s)
        {
            if (s == null) return _security;
            _lairs++;
            _security = SecurityMath.AfterClear(_security, s);
            return _security;
        }

        public static void OnRaidLanded(SecuritySection s)
        {
            if (s == null) return;
            _breaches++;
            _security = SecurityMath.AfterBreach(_security, s);
        }

        /// <summary>True when the rating is high enough to absorb this raid.</summary>
        public static bool TryCallOffRaid(SecuritySection s, float roll)
        {
            if (s == null) return false;
            float chance = SecurityMath.CallOffChance(_security, s);
            if (chance <= 0f || roll > chance) return false;
            float before = _security;
            _security = SecurityMath.Saturate(_security - s.RaidCallOffCost, s.SecurityCap);
            if (_security >= before) return false;   // nothing to spend -> no freebie
            _calledOff++;
            return true;
        }

        public static void DecayToDay(int day, SecuritySection s)
        {
            if (s == null || day <= 0) return;
            if (_lastDecayDay < 0) { _lastDecayDay = day; return; }
            // F-008: an older save rewinds the day counter. Re-anchor instead of returning, or the
            // daily decay never runs again for the rest of the session.
            if (day < _lastDecayDay) { _lastDecayDay = day; return; }
            if (day == _lastDecayDay) return;
            int days = day - _lastDecayDay;
            _lastDecayDay = day;
            _security = SecurityMath.AfterDecay(_security, days, s);
        }

        public static string StatsLine()
        {
            return "security | rating=" + _security.ToString("0.00") + " lairs=" + _lairs
                   + " breaches=" + _breaches + " calledOff=" + _calledOff;
        }
    }

    public static class SecurityPatches
    {
        private const string HarmonyId = "ifz.modpack.security";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static SecuritySection _s;
        private static bool _seeded;

        public static bool Applied { get { return _applied; } }
        internal static bool StatusAvailable { get { return _applied && _s != null && _seeded; } }

        public static void ResetSession()
        {
            SecurityControl.Reset();
            _seeded = false;
            _controller = null;
        }

        internal static void Restore(SecurityProgress progress, int day, SecuritySection settings)
        {
            SecurityControl.Restore(progress, day, settings);
            // A saved zero is still authoritative: historical lairs cannot refund spent rating.
            _seeded = progress != null;
        }

        internal static SecurityProgress Capture()
        {
            // Legacy worlds may be saved again before their hideout controller is ready.
            // Keep that initialization pending rather than persisting an invented zero.
            return _seeded || SecurityControl.Security != 0f || SecurityControl.LairsCleared != 0
                || SecurityControl.Breaches != 0 || SecurityControl.RaidsCalledOff != 0
                ? SecurityControl.Capture() : null;
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveHooks();
            if (cfg == null || !cfg.Enabled) { ResetSession(); return 0; }
            SecuritySection section = cfg.Security;
            if (section == null || !section.Enabled)
            {
                ResetSession();
                ModPackLog.VerboseInfo("security layer disabled by config");
                return 0;
            }

            Type hideouts = ReflectionUtil.FindType("Gameplay.Units.Enemy.Hideouts.HideoutsController");
            Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
            Type mood = ReflectionUtil.FindType("Gameplay.Mood.MoodController");
            if (hideouts == null || spawner == null)
            {
                ModPackLog.Warn("security layer skipped: HideoutsController/SwarmSpawner not found");
                return 0;
            }

            _s = section;
            int applied = 0;

            // 1. clearing a lair raises the rating
            MethodInfo cleared = hideouts.GetMethod("OnHideoutClearedOut",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (cleared != null)
            {
                Harmony.Patch(cleared, null, new HarmonyMethod(
                    typeof(SecurityPatches).GetMethod("LairClearedPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 2. cleared ground shrinks incoming hordes (own Harmony id: stacks with noise/escalation)
            MethodInfo aggro = spawner.GetMethod("GetAggroPoints",
                BindingFlags.Public | BindingFlags.Instance);
            if (aggro == null)
                aggro = spawner.GetMethod("GetAggroPoints",
                    BindingFlags.NonPublic | BindingFlags.Instance);
            if (aggro != null)
            {
                Harmony.Patch(aggro, null, new HarmonyMethod(
                    typeof(SecurityPatches).GetMethod("AggroPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 3. a safe colony works faster
            MethodInfo efficiency = mood == null ? null
                : mood.GetMethod("GetCurrentWorkersEfficiencyModifier", BindingFlags.Public | BindingFlags.Instance);
            if (efficiency != null)
            {
                Harmony.Patch(efficiency, null, new HarmonyMethod(
                    typeof(SecurityPatches).GetMethod("MoodEfficiencyPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("security layer armed: hooks=" + applied
                            + " perLair=" + section.PerLairCleared.ToString("0.00")
                            + " decay=" + section.DecayPerDay.ToString("0.00") + "/day"
                            + " aggro=-" + (section.MaxAggroReduction * 100f).ToString("0") + "%"
                            + " work=+" + (section.MaxEfficiencyBonus * 100f).ToString("0") + "%"
                            + " callOff=" + (section.RaidCallOffChance * 100f).ToString("0") + "%");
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
            catch (Exception e) { ModPackLog.Warn("security unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
        }

        /// <summary>Reward only hostile lairs; a player-owned lair changing hands is not pacification.</summary>
        public static void LairClearedPostfix(object __instance, object hideout)
        {
            if (__instance != null) _controller = __instance;
            if (!_applied || _s == null || !NetPatches.WorldAuthority || hideout == null) return;
            try
            {
                object fraction = GameBridge.Member(hideout, "Fraction");
                string name = fraction == null ? "" : fraction.ToString();
                if (name != "Infected" && name != "Bandits") return;
                float before = SecurityControl.Security;
                float after = SecurityControl.OnLairCleared(_s);
                ModPackLog.Info("lair cleared [" + name + "]: security "
                                + before.ToString("0.00") + " -> " + after.ToString("0.00")
                                + " (" + SecurityControl.LairsCleared + " cleared)"
                                + " | hordes x" + SecurityMath.AggroMultiplier(after, _s).ToString("0.00"));
            }
            catch (Exception e) { ModPackLog.VerboseInfo("security clear hook: " + e.Message); }
        }

        public static void AggroPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            try
            {
                float multiplier = SecurityMath.AggroMultiplier(SecurityControl.Security, _s);
                if (multiplier < 0.999f) __result *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("security aggro hook: " + e.Message); }
        }

        public static void MoodEfficiencyPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            try
            {
                float multiplier = SecurityMath.EfficiencyMultiplier(SecurityControl.Security, _s);
                if (multiplier > 1.001f) __result *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("security work hook: " + e.Message); }
        }

        /// <summary>Called from the threat director before a raid is committed.</summary>
        public static bool TryAbsorbRaid()
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return false;
            try
            {
                if (!SecurityControl.TryCallOffRaid(_s, UnityEngine.Random.value)) return false;
                ModPackLog.Info("night raid called off by patrolled ground | security now "
                                + SecurityControl.Security.ToString("0.00")
                                + " calledOff=" + SecurityControl.RaidsCalledOff);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("security call-off hook: " + e.Message);
                return false;
            }
        }

        /// <summary>Called by the threat director when a horde actually gets through.</summary>
        public static void NotifyBreach()
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return;
            SecurityControl.OnRaidLanded(_s);
        }

        public static void Tick()
        {
            if (!_applied || _s == null) return;
            try
            {
                if (GameBridge.Paused) return;
                int day = GameBridge.Day;
                if (day <= 0) return;
                if (!_seeded)
                {
                    // A loaded save already has cleared lairs; without seeding the rating would
                    // restart at zero every session. Latching before the probe succeeds used to
                    // burn the one attempt when the controller was not ready yet.
                    if (_controller == null)
                        _controller = GameBridge.Resolve("Gameplay.Units.Enemy.Hideouts.HideoutsController");
                    if (SecurityControl.LairsCleared != 0)
                    {
                        _seeded = true;
                    }
                    else
                    {
                        int cleared = SavedClearedLairs();
                        if (cleared >= 0)
                        {
                            SecurityControl.SeedFromCleared(cleared, _s);
                            _seeded = true;
                        }
                    }
                }
                SecurityControl.DecayToDay(day, _s);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("security tick: " + e.Message); }
        }

        /// <summary>
        /// Loaded saves already have cleared lairs; seed the rating so it is not reset.
        /// -1 means "probe failed, retry next tick" - 0 is a valid saved count and must
        /// remain distinguishable from an unready controller or a reflection miss.
        /// </summary>
        private static int SavedClearedLairs()
        {
            try
            {
                object controller = _controller;
                if (controller == null) return -1;
                MethodInfo m = GameBridge.Method(controller.GetType(), "GetAllClearedHideoutsCount");
                if (m == null) return -1;
                object total = m.Invoke(controller, null);
                return total is int ? (int)total : -1;
            }
            catch (Exception) { return -1; }
        }

        private static object _controller;

        public static void CaptureHideouts(object instance)
        {
            if (instance != null) _controller = instance;
        }
    }
}
