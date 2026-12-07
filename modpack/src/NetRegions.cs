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
            /// <summary>Single ASCII letter so the tactical board stays aligned.</summary>
            public char Glyph;
            public string Gives;
            public float GiveRate;      // per game hour
            public string Wants;
            public float WantRate;      // per game hour, paid only if affordable
        }

        /// <summary>
        /// A closed five-step ring: farm -> oil -> forest -> factory -> medicine -> farm.
        /// Each district wants exactly what the previous one produces. That is what turns
        /// "I am short of fuel" into "go find the oil district", instead of a dead end.
        /// </summary>
        private static readonly District[] Table =
        {
            new District { Key = "farm", Name = "农业区", Glyph = 'F',
                           Gives = "res_food_rations", GiveRate = 8f,
                           Wants = "res_drugs", WantRate = 2f },
            new District { Key = "oil",  Name = "油料区", Glyph = 'O',
                           Gives = "res_fuel", GiveRate = 5f,
                           Wants = "res_food_rations", WantRate = 3f },
            new District { Key = "wood", Name = "林区",   Glyph = 'W',
                           Gives = "res_wood", GiveRate = 9f,
                           Wants = "res_fuel", WantRate = 2f },
            new District { Key = "mill", Name = "工业区", Glyph = 'M',
                           Gives = "res_ammo", GiveRate = 6f,
                           Wants = "res_wood", WantRate = 3f },
            new District { Key = "med",  Name = "医药区", Glyph = 'D',
                           Gives = "res_drugs", GiveRate = 2f,
                           Wants = "res_ammo", WantRate = 2f }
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
                    string keep = NetCoop.CurrentOwner;
                    try
                    {
                        NetCoop.Enter(b.Owner);
                        if (!NetCoop.Gain(d.Gives, d.GiveRate)) continue;
                        float held = NetCoop.Balance(d.Wants);
                        if (CanPay(d, held)) NetCoop.MoveExact(b.Owner, null, d.Wants, d.WantRate);
                        paid++;
                    }
                    finally { NetCoop.Enter(keep); }
                }
            }
            if (paid > 0) Grants += paid;
            return paid;
        }

        /// <summary>The district that produces what this one is short of.</summary>
        public static District PartnerFor(District d)
        {
            if (d == null) return null;
            for (int i = 0; i < Table.Length; i++)
                if (Table[i].Gives == d.Wants) return Table[i];
            return null;
        }

        /// <summary>Which seated players are standing in a district, for a trade hint.</summary>
        public static List<string> SeatsIn(District d)
        { return SeatsIn(d, 0); }

        private static List<string> SeatsIn(District d, int limit)
        {
            if (d == null) return new List<string>();
            IReadOnlyList<NetBases.Base> bases = NetBases.All;
            int capacity = limit > 0 ? Math.Min(limit, bases.Count) : bases.Count;
            var list = new List<string>(capacity);
            var seen = new HashSet<string>(capacity, StringComparer.Ordinal);
            for (int i = 0; i < bases.Count; i++)
            {
                NetBases.Base b = bases[i];
                if (b == null || !b.Alive) continue;
                if (ReferenceEquals(ProfileFor(b.X, b.Z), d) && seen.Add(b.Owner))
                {
                    list.Add(b.Owner);
                    if (limit > 0 && list.Count >= limit) break;
                }
            }
            return list;
        }

        /// <summary>"Short of X -> the Y district: 乙" — answers who to trade with, not just what.</summary>
        public static string TradeHintLine(string owner)
        {
            NetBases.Base mine = NetBases.Of(owner);
            if (mine == null) return "";
            District here = ProfileFor(mine.X, mine.Z);
            District partner = PartnerFor(here);
            if (partner == null) return "";
            List<string> seats = SeatsIn(partner, 3);
            if (seats.Count == 0)
                return "缺" + Friendly(here.Wants) + "：房里没有" + partner.Name + "，先交易再说";
            string names = "";
            for (int i = 0; i < seats.Count && i < 3; i++)
            {
                if (i > 0) names += "、";
                names += NetPeerRegistry.NameOf(seats[i]);
            }
            return "缺" + Friendly(here.Wants) + " → " + partner.Name + "：" + names;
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
            // Shared with the stockroom/contract panels so one id never gets two names.
            return NetTreasury.Word(id);
        }
    }
}
