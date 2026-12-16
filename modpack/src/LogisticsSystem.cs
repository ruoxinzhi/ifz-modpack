using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Supply chain. Vanilla has resources but no weather-driven demand: you can hold a winter in
    /// a wooden shed with an empty fuel tank and nobody notices. This system gives stockpiles a
    /// job - every game hour the colony burns fuel (falling back to firewood) proportional to how
    /// cold it is, and whatever share of that demand it could not meet becomes the cold work
    /// penalty from the weather layer. Hot spells rot stored perishables instead, so a heatwave
    /// eats the buffer you were saving for winter. Both sinks are real container operations, so
    /// the numbers on the storage panel actually move.
    /// </summary>
    [Serializable]
    public class LogisticsSection
    {
        public bool Enabled = true;
        public float CheckHours = 1f;

        // --- heating: fuel first, firewood as the fallback ---
        public float HeatingStartTemperature = 10f;   // below this the stoves are lit
        public float HeatingFullColdTemperature = -12f; // demand saturates here
        public float FuelPerHour = 0.45f;             // units of res_fuel per hour at full demand
        public float WoodPerHour = 1.10f;             // units of res_wood for the same heat
        public float LowCoverageWarning = 0.5f;

        // --- spoilage: heat rots what the cold would have kept ---
        public float SpoilageStartTemperature = 20f;
        public float SpoilagePerDegreePerDay = 0.006f; // +0.6% per day per degree above the threshold
        public float MaxSpoilagePerDay = 0.06f;        // never more than 6% of a stack per day
        public float MinSpoilageAmount = 0.05f;        // do not shave crumbs

        public float LogIntervalSeconds = 1800f;
    }

    public static class LogisticsMath
    {
        /// <summary>0 = no heating needed, 1 = the stoves are at full blast.</summary>
        public static float HeatingDemand(float temperature, LogisticsSection s)
        {
            if (s == null) return 0f;
            return EnvMath.Ramp(temperature, s.HeatingStartTemperature, s.HeatingFullColdTemperature);
        }

        public static float FuelNeed(float demand, float hours, LogisticsSection s)
        {
            if (s == null || demand <= 0f || hours <= 0f) return 0f;
            return demand * hours * s.FuelPerHour;
        }

        public static float WoodNeed(float demand, float hours, LogisticsSection s)
        {
            if (s == null || demand <= 0f || hours <= 0f) return 0f;
            return demand * hours * s.WoodPerHour;
        }

        /// <summary>Share of the heat demand that was actually paid for.</summary>
        public static float Coverage(float heatUnits, float demandUnits)
        {
            if (demandUnits <= 0.0001f) return 1f;
            return EnvMath.Clamp01(heatUnits / demandUnits);
        }

        public static float SpoilageFractionPerDay(float temperature, LogisticsSection s)
        {
            if (s == null) return 0f;
            float above = temperature - s.SpoilageStartTemperature;
            if (above <= 0f) return 0f;
            float fraction = above * s.SpoilagePerDegreePerDay;
            return fraction > s.MaxSpoilagePerDay ? s.MaxSpoilagePerDay : fraction;
        }

        public static float SpoilageAmount(float quantity, float temperature, float hours, LogisticsSection s)
        {
            if (quantity <= 0f || hours <= 0f) return 0f;
            return quantity * SpoilageFractionPerDay(temperature, s) * (hours / 24f);
        }
    }

    /// <summary>Colony-wide supply ledger. HeatingCoverage is read by the weather layer.</summary>
    public static class LogisticsState
    {
        internal sealed class Ledger
        { internal float Coverage, Fuel, Wood, Spoiled; internal int Checks, ShortChecks; }
        private static readonly Dictionary<string, Ledger> Colonies = new Dictionary<string, Ledger>(StringComparer.Ordinal);
        internal static Ledger For(string owner)
        { Ledger value; return Colonies.TryGetValue(owner, out value) ? value : null; }
        private static readonly Ledger Empty = new Ledger();
        private static Ledger Local { get { return For(GameplayColonies.LocalOwner) ?? Empty; } }
        public static float HeatingCoverage { get { return Local.Coverage; } }
        public static float FuelBurned { get { return Local.Fuel; } }
        public static float WoodBurned { get { return Local.Wood; } }
        public static float Spoiled { get { return Local.Spoiled; } }
        public static int Checks { get { return Local.Checks; } }
        public static int ShortChecks { get { return Local.ShortChecks; } }

        // F-009: "no heating settlement" must read as "no heating", not "fully heated". The weather
        // layer multiplies the cold penalty by (1 - coverage), so a default of 1 silently cancelled
        // the whole cold mechanic whenever this layer was switched off.
        public static void Reset()
        {
            Colonies.Clear();
        }

        public static void RecordHeating(float fuel, float wood, float coverage, bool shortOfFuel)
        { RecordHeatingFor(GameplayColonies.LocalOwner, fuel, wood, coverage, shortOfFuel); }

        internal static void RecordHeatingFor(string owner, float fuel, float wood, float coverage, bool shortOfFuel)
        {
            Ledger state = For(owner);
            if (state == null) Colonies[owner] = state = new Ledger();
            state.Fuel += fuel; state.Wood += wood; state.Coverage = coverage; state.Checks++;
            if (shortOfFuel) state.ShortChecks++;
        }

        public static void RecordSpoilage(float amount)
        { RecordSpoilageFor(GameplayColonies.LocalOwner, amount); }

        internal static void RecordSpoilageFor(string owner, float amount)
        {
            Ledger state = For(owner);
            if (state == null) Colonies[owner] = state = new Ledger();
            state.Spoiled += amount;
        }

        internal static float CoverageFor(string owner)
        { Ledger state = For(owner); return state == null ? 0f : state.Coverage; }

        internal static bool TryHeatingFor(string owner, out float coverage, out int checks, out int shortChecks)
        {
            Ledger state = For(owner);
            coverage = state == null ? 0f : state.Coverage;
            checks = state == null ? 0 : state.Checks;
            shortChecks = state == null ? 0 : state.ShortChecks;
            return checks > 0;
        }

        internal static void ApplyRemote(string owner, float coverage, float fuel, float wood, float spoiled, int checks, int shortChecks)
        { Colonies[owner] = new Ledger { Coverage = coverage, Fuel = fuel, Wood = wood, Spoiled = spoiled, Checks = checks, ShortChecks = shortChecks }; }

        public static string StatsLine(LogisticsSection s)
        {
            return "logistics | fuel=" + FuelBurned.ToString("0.0")
                   + " wood=" + WoodBurned.ToString("0.0")
                   + " heat=" + (HeatingCoverage * 100f).ToString("0") + "%"
                   + " spoiled=" + Spoiled.ToString("0.0")
                   + " short=" + ShortChecks + "/" + Checks;
        }
    }

    public static class LogisticsPatches
    {
        private const string HarmonyId = "ifz.modpack.logistics";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static LogisticsSection _s;
        private static bool _weatherEnabled;
        private static float _accum;
        private static float _lastSample = -1f;
        private static float _lastLog = -1f;
        private static readonly HashSet<string> WarnedShortage = new HashSet<string>(StringComparer.Ordinal);

        private static readonly string[] Perishables =
        {
            "res_food_rations", "res_meat", "res_vegetables", "res_grain"
        };

        public static bool Applied { get { return _applied; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            LogisticsSection section = cfg.Logistics;
            if (section == null || !section.Enabled)
            {
                // F-009: the weather layer reads HeatingCoverage. Leaving the previous value (or the
                // old 1f default) here means "the colony is fully heated", which would erase the
                // cold penalty while this layer is off. No settlement = no heat.
                LogisticsState.Reset();
                ModPackLog.VerboseInfo("logistics layer disabled by config; heating coverage reset to 0");
                return 0;
            }

            Type stockrooms = ReflectionUtil.FindType("Controllers.StockroomsController");
            MethodInfo quantity = stockrooms == null ? null
                : stockrooms.GetMethod("GetResourceQuantity", BindingFlags.Public | BindingFlags.Instance);
            if (quantity == null)
            {
                ModPackLog.Warn("logistics layer skipped: StockroomsController.GetResourceQuantity not found");
                return 0;
            }

            _s = section;
            _weatherEnabled = cfg.Weather != null && cfg.Weather.Enabled;
            _accum = 0f;
            _lastSample = -1f;
            _lastLog = -1f;
            WarnedShortage.Clear();

            // The demand side reads the environmental sample, which the weather layer owns. If a
            // user turns the weather layer off, heating never has a temperature to work from - say
            // so instead of silently burning nothing.
            if (cfg.Weather != null && cfg.Weather.Enabled)
                EnvironmentModel.Configure(cfg.Weather);
            else
                ModPackLog.Warn("logistics: weather layer is off - heating demand needs its "
                                + "temperature sample, so fuel will not be burned");

            int applied = 0;
            Harmony.Patch(quantity, null, new HarmonyMethod(
                typeof(LogisticsPatches).GetMethod("CaptureStockroomsPostfix",
                    BindingFlags.Public | BindingFlags.Static)));
            applied++;

            _applied = applied > 0;
            ModPackLog.Info("logistics layer armed: hooks=" + applied
                            + " heat<=" + section.HeatingStartTemperature + "C"
                            + " fuel=" + section.FuelPerHour.ToString("0.00") + "/h"
                            + " wood=" + section.WoodPerHour.ToString("0.00") + "/h"
                            + " spoil>=" + section.SpoilageStartTemperature + "C"
                            + " max=" + (section.MaxSpoilagePerDay * 100f).ToString("0.0") + "%/day");
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("logistics unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _weatherEnabled = false;
            ResetSession();
        }

        public static void ResetSession()
        {
            _accum = 0f;
            _lastSample = -1f;
            _lastLog = -1f;
            WarnedShortage.Clear();
            LogisticsState.Reset();
        }

        /// <summary>The stockroom is a scene singleton; any call to it hands us the live instance.</summary>
        public static void CaptureStockroomsPostfix(object __instance)
        {
            if (__instance != null) GameBridge.CaptureStockrooms(__instance);
        }

        public static void Tick()
        {
            if (!_applied || _s == null) return;
            try
            {
                if (GameBridge.Paused) return;
                float now = GameBridge.Now;
                if (now <= 0f) return;
                if (_lastSample < 0f) { _lastSample = now; return; }
                float dt = now - _lastSample;
                // F-008: an older save rewinds GameplayTime to 0. Re-anchor, or heating/spoilage
                // stay frozen for the rest of the session.
                if (dt <= 0f) { _lastSample = now; return; }
                _lastSample = now;
                if (dt > 5f) dt = 5f;             // a long hitch must not burn a whole day of fuel
                _accum += dt;
                float hour = GameBridge.HourSeconds;
                if (_accum < Mathf.Max(0.25f, _s.CheckHours) * hour) return;
                _accum = 0f;
                Check();
            }
            catch (Exception e) { ModPackLog.VerboseInfo("logistics tick: " + e.Message); }
        }

        /// <summary>One supply check: burn heating fuel, then let the heat rot the perishables.</summary>
        public static void Check()
        {
            if (_s == null || !_weatherEnabled) return;
            foreach (string owner in GameplayColonies.Owners()) CheckColony(owner);
            float now = GameBridge.Now;
            if (_lastLog < 0f) { _lastLog = now; return; }
            float interval = _s.LogIntervalSeconds > 60f ? _s.LogIntervalSeconds : 60f;
            if (now - _lastLog < interval) return;
            _lastLog = now;
            ModPackLog.Info(LogisticsState.StatsLine(_s));
        }

        private static void CheckColony(string owner)
        {
            float hours = _s.CheckHours > 0f ? _s.CheckHours : 1f;
            float temperature = EnvironmentModel.Temperature;

            float fuel = GameplayColonies.Resource(owner, "res_fuel");
            float wood = GameplayColonies.Resource(owner, "res_wood");
            if (fuel < 0f || wood < 0f) return;      // no settlement from an incomplete stock reading

            float demand = EnvironmentModel.Valid ? LogisticsMath.HeatingDemand(temperature, _s) : 0f;
            float demandUnits = demand * hours;
            float fuelNeed = LogisticsMath.FuelNeed(demand, hours, _s);
            float woodNeed = LogisticsMath.WoodNeed(demand, hours, _s);

            float burnedFuel = 0f;
            float burnedWood = 0f;

            if (fuelNeed > 0.001f && fuel > 0f)
            {
                float want = fuel < fuelNeed ? fuel : fuelNeed;
                if (GameplayColonies.Consume(owner, "res_fuel", want)) burnedFuel = want;
            }
            float covered = _s.FuelPerHour > 0.0001f ? burnedFuel / _s.FuelPerHour : demandUnits;
            float remaining = demandUnits - covered;
            if (remaining > 0.001f && woodNeed > 0f && wood > 0f)
            {
                float want = _s.WoodPerHour > 0.0001f ? remaining * _s.WoodPerHour : woodNeed;
                if (want > wood) want = wood;
                if (GameplayColonies.Consume(owner, "res_wood", want)) burnedWood = want;
            }

            float units = covered + (_s.WoodPerHour > 0.0001f ? burnedWood / _s.WoodPerHour : 0f);
            float coverage = LogisticsMath.Coverage(units, demandUnits);
            bool shortOfFuel = demandUnits > 0.001f && coverage < 0.999f;
            LogisticsState.RecordHeatingFor(owner, burnedFuel, burnedWood, coverage, shortOfFuel);

            if (shortOfFuel && !WarnedShortage.Contains(owner) && coverage < _s.LowCoverageWarning)
            {
                WarnedShortage.Add(owner);
                GameplayPresentation.RecordEvent(owner, "供暖不足", "本次供暖需求覆盖 " + (coverage * 100f).ToString("0")
                    + "%；气温 " + temperature.ToString("0.0") + " C。燃料不足时会改用木材，未满足的供暖需求会保留寒冷效率惩罚。", 0f);
                ModPackLog.Info("logistics: heating short | owner=" + owner + " | " + temperature.ToString("0.0") + "C"
                                + " demand=" + demandUnits.ToString("0.00")
                                + " fuel=" + fuel.ToString("0.0") + " wood=" + wood.ToString("0.0")
                                + " coverage=" + (coverage * 100f).ToString("0") + "%"
                                + " -> cold work penalty applies");
            }
            else if (coverage > 0.999f)
            {
                if (WarnedShortage.Remove(owner)) GameplayPresentation.RecordEvent(owner, "供暖不再短缺",
                    "本次热量需求已完全覆盖；累计燃料 " + LogisticsState.For(owner).Fuel.ToString("0.##")
                    + "、木材 " + LogisticsState.For(owner).Wood.ToString("0.##") + "。", 0f);
            }
            Spoil(owner, temperature, hours);
        }

        /// <summary>Heat spoils stored food. Below the threshold nothing rots (it is a freezer out there).</summary>
        private static void Spoil(string owner, float temperature, float hours)
        {
            float fraction = LogisticsMath.SpoilageFractionPerDay(temperature, _s);
            if (fraction <= 0f) return;
            float spoiledNow = 0f;
            for (int i = 0; i < Perishables.Length; i++)
            {
                string id = Perishables[i];
                float quantity = GameplayColonies.Resource(owner, id);
                if (quantity <= 0f) continue;
                float amount = LogisticsMath.SpoilageAmount(quantity, temperature, hours, _s);
                if (amount < _s.MinSpoilageAmount) continue;
                if (GameplayColonies.Consume(owner, id, amount))
                {
                    spoiledNow += amount;
                    LogisticsState.RecordSpoilageFor(owner, amount);
                }
            }
            if (spoiledNow > 0f)
            {
                ModPackLog.VerboseInfo("logistics: spoilage " + spoiledNow.ToString("0.00")
                                       + " at " + temperature.ToString("0.0") + "C"
                                       + " (" + (fraction * 100f).ToString("0.0") + "%/day)");
            }
        }
    }
}
