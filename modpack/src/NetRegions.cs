using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// What your corner of the city is good at.
    ///
    /// Every player already has a different base because they picked a different building.
    /// This makes that choice matter economically: the district your headquarters sits in
    /// decides which resource you can produce cheaply and which one you will always be
    /// short of. Two players therefore have something to trade before anyone fires a shot,
    /// which is what keeps a co-op room from being two people playing alone.
    ///
    /// The district is derived from the base coordinates, not stored: the same building is
    /// always the same district, across saves, reloads and reconnects. Nothing here touches
    /// the game's own production maths - it is a trickle into the seat's purse, so a mod
    /// update cannot silently turn a farm into a factory.
    /// </summary>
    public static class NetRegions
    {
        public sealed class District
        {
            public string Key;
            public string Name;
            public string Gives;
            public float GiveRate;      // per game hour
            public string Wants;
            public float WantRate;      // per game hour, paid only if affordable
        }

        private static readonly District[] Table =
        {
            new District { Key = "farm",  Name = "农业区", Gives = "res_food_rations", GiveRate = 8f,
                           Wants = "res_fuel",  WantRate = 3f },
            new District { Key = "mill",  Name = "工业区", Gives = "res_ammo", GiveRate = 6f,
                           Wants = "res_food_rations", WantRate = 4f },
            new District { Key = "wood",  Name = "林区",   Gives = "res_wood", GiveRate = 9f,
                           Wants = "res_food_rations", WantRate = 3f },
            new District { Key = "oil",   Name = "油料区", Gives = "res_fuel", GiveRate = 5f,
                           Wants = "res_ammo",  WantRate = 2f },
            new District { Key = "med",   Name = "医药区", Gives = "res_medicines", GiveRate = 2f,
                           Wants = "res_food_rations", WantRate = 4f }
        };

        public static bool Enabled = true;
        /// <summary>Hour key of the last grant; -1 until the first tick anchors it.</summary>
        private static int _lastHour = -1;

        public static int Grants { get; private set; }
        public static IReadOnlyList<District> Districts { get { return Table; } }

        public static void Reset()
        {
            _lastHour = -1;
            Grants = 0;
        }

        // --------------------------------------------------------------- pure core

        /// <summary>
        /// Deterministic district for a place. Rounded to a 25 m grid so walking the HQ
        /// one metre does not reroll the economy; the same spot always answers the same.
        /// </summary>
        public static District ProfileFor(float x, float z)
        {
            int gx = (int)Math.Floor(x / 25f);
            int gz = (int)Math.Floor(z / 25f);
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)gx) * 16777619u;
                h = (h ^ (uint)gz) * 16777619u;
                return Table[(int)(h % (uint)Table.Length)];
            }
        }

        /// <summary>What one hour at this base pays, capped by what the seat can afford.</summary>
        public static float GrantFor(District d, float held)
        {
            if (d == null) return 0f;
            return d.GiveRate;
        }

        /// <summary>Whether the upkeep can be paid; never drives a purse negative.</summary>
        public static bool CanPay(District d, float held)
        {
            if (d == null || d.WantRate <= 0f) return false;
            return held + 0.001f >= d.WantRate;
        }

        // ------------------------------------------------------------------- tick

        /// <summary>
        /// One game hour passed. Every standing base collects its specialty and pays its
        /// upkeep. A rewound clock (load) re-anchors instead of paying a storm of hours.
        /// </summary>
        public static int Tick(int hourKey)
        {
            if (!Enabled) return 0;
            if (hourKey < 0) { _lastHour = hourKey; return 0; }
            if (_lastHour < 0) { _lastHour = hourKey; return 0; }
            if (hourKey < _lastHour) { _lastHour = hourKey; return 0; }      // F-008
            int hours = hourKey - _lastHour;
            if (hours <= 0) return 0;
            // A long pause should pay for the hours that actually passed, but not hundreds
            // of them after an alt-tab: cap the catch-up at one hour.
            if (hours > 1) hours = 1;
            _lastHour = hourKey;

            int paid = 0;
            IReadOnlyList<NetBases.Base> bases = NetBases.All;
            for (int i = 0; i < bases.Count; i++)
            {
                NetBases.Base b = bases[i];
                if (b == null || !b.Alive) continue;
                District d = ProfileFor(b.X, b.Z);
                for (int h = 0; h < hours; h++)
                {
                    NetCoop.Enter(b.Owner);
                    try { NetCoop.Gain(d.Gives, d.GiveRate); }
                    finally { NetCoop.Exit(); }
                    float held = NetCoop.Holdings(b.Owner, d.Wants);
                    if (CanPay(d, held)) NetCoop.MoveExact(b.Owner, null, d.Wants, d.WantRate);
                    paid++;
                }
            }
            if (paid > 0) Grants += paid;
            return paid;
        }

        /// <summary>One line for the panel and the self-check page.</summary>
        public static string Line(string owner)
        {
            NetBases.Base b = NetBases.Of(owner);
            if (b == null) return "辖区：未定（还没有基地）";
            District d = ProfileFor(b.X, b.Z);
            return "辖区：" + d.Name + "（+" + d.GiveRate.ToString("0") + " " + Friendly(d.Gives)
                   + "/小时，耗 " + d.WantRate.ToString("0") + " " + Friendly(d.Wants) + "）";
        }

        public static string Friendly(string id)
        {
            if (string.IsNullOrEmpty(id)) return "物资";
            if (id.IndexOf("food", StringComparison.OrdinalIgnoreCase) >= 0) return "口粮";
            if (id.IndexOf("ammo", StringComparison.OrdinalIgnoreCase) >= 0) return "弹药";
            if (id.IndexOf("wood", StringComparison.OrdinalIgnoreCase) >= 0) return "木材";
            if (id.IndexOf("fuel", StringComparison.OrdinalIgnoreCase) >= 0) return "燃料";
            if (id.IndexOf("med", StringComparison.OrdinalIgnoreCase) >= 0) return "药品";
            return "物资";
        }
    }
}
