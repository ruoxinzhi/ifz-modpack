using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Two living headquarters in one authoritative world.
    ///
    /// The game hard-codes a single static HqController.MainHeadquarter and 110 call sites
    /// read it. We do NOT rewrite those. The insight: a second HQ is just another Structure
    /// whose draft is bld_hq (Structure.IsHq => Draft.IsHq), and the game already keeps a pool
    /// of such buildings (_availableHq). So the second base is a real, native HQ building,
    /// registered here, and only three routes are redirected:
    ///   1. claim/reclaim  - AdaptImmediately(bld_hq) on the picked building
    ///   2. swarm targeting- Swarm.StartAttackingHq prefix splits groups between the bases
    ///   3. defeat         - GameOverController.HandleHqFallen prefix only fails when both are gone
    /// Everything else (warehouse, residents, spawning, damage) stays native on the HQ object.
    ///
    /// Pure logic (registry, target split, defeat verdict) is reflection-free and asserted
    /// offline; the Harmony/reflection shell is a thin adapter.
    /// </summary>
    public static class NetBases
    {
        public const string HostOwner = "host";
        public const string GuestOwner = "guest";

        /// <summary>One registered headquarters. Key is stable across a save.</summary>
        public sealed class Base
        {
            public string Key;          // Structure.GetId() - stable identity
            public string Owner;        // host | guest
            public float X, Z;
            public bool Alive = true;
            public object Structure;    // live Structure object (null offline)
            public int FallenDay;       // -1 while alive
        }

        private static readonly List<Base> Bases = new List<Base>();

        /// <summary>How the next horde wave is split. -1 = alternate, 0..1 = share to guest.</summary>
        public static float GuestShare = 0.5f;
        private static int _waveCounter;

        public static IReadOnlyList<Base> All { get { return Bases; } }
        public static int Count { get { return Bases.Count; } }
        public static int AliveCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Bases.Count; i++) if (Bases[i].Alive) n++;
                return n;
            }
        }

        // ------------------------------------------------------------- pure logic

        /// <summary>Register or refresh a base. Same key + owner replaces in place.</summary>
        public static Base Register(string key, string owner, float x, float z, object structure)
        {
            if (string.IsNullOrEmpty(key) || (owner != HostOwner && owner != GuestOwner)) return null;

            // One building, one owner: don't let a second player claim a standing base.
            Base claimed = Find(key);
            if (claimed != null && claimed.Owner != owner) return null;

            // One base per owner: claiming a new building retires the previous one instead
            // of stacking a second. Stacking made AliveCount grow, which silently loosened
            // the "all bases lost" defeat condition and left the horde attacking a base the
            // player had already moved away from.
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Owner == owner && Bases[i].Key != key && Bases[i].Alive)
                {
                    Bases[i].Alive = false;
                    Bases[i].FallenDay = -1;   // moved away, not destroyed
                }

            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Key == key && Bases[i].Owner == owner)
                {
                    Bases[i].X = x;
                    Bases[i].Z = z;
                    Bases[i].Structure = structure;
                    Bases[i].Alive = true;
                    Bases[i].FallenDay = -1;
                    return Bases[i];
                }
            Base b = new Base
            {
                Key = key, Owner = owner, X = x, Z = z,
                Structure = structure, Alive = true, FallenDay = -1
            };
            Bases.Add(b);
            return b;
        }

        /// <summary>Mark a base fallen. Returns true if this was the last living base.</summary>
        public static bool Fallen(string key, int day)
        {
            Base b = Find(key);
            if (b == null || !b.Alive) return AliveCount == 0;
            b.Alive = false;
            b.FallenDay = day;
            return AliveCount == 0;
        }

        public static Base Find(string key)
        {
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Key == key) return Bases[i];
            return null;
        }

        /// <summary>The one base belonging to an owner, if it is still standing.</summary>
        public static Base Of(string owner)
        {
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Owner == owner && Bases[i].Alive) return Bases[i];
            return null;
        }

        public static void Reset()
        {
            Bases.Clear();
            _waveCounter = 0;
        }

        /// <summary>
        /// Which base the i-th horde group should attack. When only one base stands,
        /// everything targets it. Otherwise split by the configured guest share, with a
        /// deterministic alternating tie-break so one wave does not starve either base.
        /// Returns the owner string, or null when nobody is standing.
        /// </summary>
        public static string TargetOwner(int index)
        {
            if (AliveCount == 0) return null;
            Base host = Of(HostOwner);
            Base guest = Of(GuestOwner);
            if (host == null) return guest.Owner;
            if (guest == null) return host.Owner;
            float share = GuestShare;
            if (share < 0f) share = 0.5f;
            if (share > 1f) share = 1f;
            int perWave = (int)(share * 100f);
            int slot = ((index + _waveCounter) * 37) % 100;
            return slot < perWave ? guest.Owner : host.Owner;
        }

        /// <summary>Advance the wave tie-break. Called once per swarm target pass.</summary>
        public static void NextWave() { _waveCounter++; }

        /// <summary>
        /// Defeat verdict: lose only when no base is left standing. A single fallen base
        /// never ends the run - its owner can claim another building.
        /// </summary>
        public static bool ShouldLose()
        {
            return AliveCount == 0;
        }

        /// <summary>Persisted form of a base (no live object reference).</summary>
        public sealed class SaveData
        {
            public string Key;
            public string Owner;
            public float X, Z;
            public bool Alive;
            public int FallenDay;
        }

        public static List<SaveData> Export()
        {
            var list = new List<SaveData>();
            for (int i = 0; i < Bases.Count; i++)
            {
                Base b = Bases[i];
                list.Add(new SaveData
                {
                    Key = b.Key, Owner = b.Owner, X = b.X, Z = b.Z,
                    Alive = b.Alive, FallenDay = b.FallenDay
                });
            }
            return list;
        }

        /// <summary>Restore bases from a save. Live Structure references are re-bound by the
        /// host on connect; here we only restore identity, owner, place and status.</summary>
        public static void Import(List<SaveData> list)
        {
            Bases.Clear();
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                SaveData s = list[i];
                if (s == null || string.IsNullOrEmpty(s.Key)) continue;
                Base b = Register(s.Key, s.Owner, s.X, s.Z, null);
                if (b != null) { b.Alive = s.Alive; b.FallenDay = s.FallenDay; }
            }
        }

        /// <summary>Newest record for an owner, alive or not. Used for the status line.</summary>
        private static Base Latest(string owner)
        {
            for (int i = Bases.Count - 1; i >= 0; i--)
                if (Bases[i].Owner == owner) return Bases[i];
            return null;
        }

        /// <summary>
        /// One entry per side, not one per claim: after moving a base the old records stay
        /// in the list (they are history), but the HUD must show where each side stands now.
        /// </summary>
        public static string Line()
        {
            if (Bases.Count == 0) return "无基地";
            Base h = Of(HostOwner) ?? Latest(HostOwner);
            Base g = Of(GuestOwner) ?? Latest(GuestOwner);
            string s = "房主" + (h == null ? "—" : (h.Alive ? "在" : "失守"));
            s += " · 朋友" + (g == null ? "—" : (g.Alive ? "在" : "失守"));
            return s + "（" + AliveCount + " 座在守）";
        }
    }
}
