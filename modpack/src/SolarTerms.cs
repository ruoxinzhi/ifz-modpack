using System;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// One of the 24 Chinese solar terms (节气), anchored to the game's own 365-day calendar
    /// (TimeController.DayOfYearInGame). Growth = how fast a farmland production cycle fills;
    /// Yield = how much one harvest delivers; Frost = how badly a cold snap hurts this term.
    /// </summary>
    public sealed class SolarTerm
    {
        public readonly string Name;
        public readonly int StartDay;
        public readonly float Growth;
        public readonly float Yield;
        public readonly float Frost;

        public SolarTerm(string name, int startDay, float growth, float yield, float frost)
        {
            Name = name;
            StartDay = startDay;
            Growth = growth;
            Yield = yield;
            Frost = frost;
        }
    }

    /// <summary>
    /// Pure model, no Unity/game types, so the whole agricultural curve can be asserted offline.
    /// The numbers follow real farming logic rather than a sine wave: two sowing windows, a
    /// summer peak, a heat-wave dip, a second autumn harvest, then a hard winter dormancy.
    /// </summary>
    public static class SolarTerms
    {
        public const int DaysPerYear = 365;

        // startDay = DayOfYearInGame (Jan 1 = 0) of the term's approximate date.
        private static readonly SolarTerm[] Terms =
        {
            new SolarTerm("小寒",   4, 0.20f, 0.30f, 1.00f),
            new SolarTerm("大寒",  19, 0.20f, 0.30f, 1.00f),
            new SolarTerm("立春",  34, 0.45f, 0.55f, 0.70f),
            new SolarTerm("雨水",  49, 0.60f, 0.70f, 0.50f),
            new SolarTerm("惊蛰",  63, 0.90f, 0.90f, 0.25f),
            new SolarTerm("春分",  78, 1.05f, 1.00f, 0.10f),
            new SolarTerm("清明",  93, 1.15f, 1.05f, 0.05f),
            new SolarTerm("谷雨", 108, 1.20f, 1.10f, 0.00f),
            new SolarTerm("立夏", 124, 1.25f, 1.15f, 0.00f),
            new SolarTerm("小满", 139, 1.25f, 1.20f, 0.00f),
            new SolarTerm("芒种", 155, 1.20f, 1.30f, 0.00f),
            new SolarTerm("夏至", 171, 1.15f, 1.30f, 0.00f),
            new SolarTerm("小暑", 186, 0.90f, 1.00f, 0.00f),
            new SolarTerm("大暑", 202, 0.80f, 0.85f, 0.00f),   // heat wave
            new SolarTerm("立秋", 218, 0.95f, 1.05f, 0.00f),
            new SolarTerm("处暑", 233, 1.10f, 1.20f, 0.00f),   // second harvest window
            new SolarTerm("白露", 249, 1.05f, 1.10f, 0.05f),
            new SolarTerm("秋分", 264, 1.00f, 1.05f, 0.10f),
            new SolarTerm("寒露", 280, 0.80f, 0.90f, 0.35f),
            new SolarTerm("霜降", 295, 0.60f, 0.70f, 0.70f),
            new SolarTerm("立冬", 310, 0.35f, 0.45f, 0.90f),
            new SolarTerm("小雪", 325, 0.25f, 0.35f, 1.00f),
            new SolarTerm("大雪", 340, 0.20f, 0.30f, 1.00f),
            new SolarTerm("冬至", 354, 0.20f, 0.30f, 1.00f),
        };

        public static int Count { get { return Terms.Length; } }

        public static SolarTerm At(int index)
        {
            return Terms[((index % Terms.Length) + Terms.Length) % Terms.Length];
        }

        /// <summary>Days before Jan 5 belong to 冬至, which straddles the year boundary.</summary>
        public static int IndexForDay(int dayOfYear)
        {
            int day = ((dayOfYear % DaysPerYear) + DaysPerYear) % DaysPerYear;
            for (int i = Terms.Length - 1; i >= 0; i--)
                if (day >= Terms[i].StartDay) return i;
            return Terms.Length - 1;
        }

        public static SolarTerm ForDay(int dayOfYear)
        {
            return At(IndexForDay(dayOfYear));
        }

        /// <summary>Extra multiplier from an actual cold snap; 1 = no frost.</summary>
        public static float FrostFactor(SolarTerm term, float temperature,
                                        float frostTemperature, float maxFrostPenalty)
        {
            if (term == null || term.Frost <= 0f || temperature >= frostTemperature) return 1f;
            float cold = Mathf.Clamp01((frostTemperature - temperature) / 10f);
            float penalty = Mathf.Clamp01(maxFrostPenalty) * term.Frost * cold;
            return Mathf.Max(0.05f, 1f - penalty);
        }

        public static float GrowthFactor(SolarTerm term, float temperature,
                                         float frostTemperature, float maxFrostPenalty)
        {
            if (term == null) return 1f;
            return Mathf.Max(0.05f, term.Growth * FrostFactor(term, temperature,
                                                              frostTemperature, maxFrostPenalty));
        }

        public static float YieldFactor(SolarTerm term, float temperature,
                                        float frostTemperature, float maxFrostPenalty)
        {
            if (term == null) return 1f;
            return Mathf.Max(0.05f, term.Yield * FrostFactor(term, temperature,
                                                             frostTemperature, maxFrostPenalty));
        }

        public static bool IsFrost(SolarTerm term, float temperature, float frostTemperature)
        {
            return term != null && term.Frost > 0f && temperature < frostTemperature;
        }

        public static string Display(SolarTerm term, float temperature,
                                     float frostTemperature, float maxFrostPenalty)
        {
            if (term == null) return "";
            float g = GrowthFactor(term, temperature, frostTemperature, maxFrostPenalty);
            float y = YieldFactor(term, temperature, frostTemperature, maxFrostPenalty);
            string frost = IsFrost(term, temperature, frostTemperature) ? "霜冻" : "无";
            return "节气 " + term.Name + "  生长 " + (g * 100f).ToString("0") + "%"
                   + "  收成 " + (y * 100f).ToString("0") + "%  霜冻 " + frost;
        }
    }
}
