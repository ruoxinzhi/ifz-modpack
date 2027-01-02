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
            public float Partial = 1f;
            public bool Horizontal;
            public float Length, Rotation;
        }

        private static readonly List<Base> Bases = new List<Base>();
        private static readonly Dictionary<string, Base> ByKey = new Dictionary<string, Base>(StringComparer.Ordinal);

        /// <summary>How the next horde wave is split. -1 = alternate, 0..1 = share to guest.</summary>
        public static float GuestShare = 0.5f;
        private static int _waveCounter;

        public static IReadOnlyList<Base> All { get { return Bases; } }
        public static int Count { get { return Bases.Count; } }
        public static int Revision { get; private set; }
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
            // Any seated owner can hold a base now (p0..p7). The old two-constant check
            // was the 1v1 model leaking into the data layer.
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner)) return null;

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
                    if (!Bases[i].Alive || Bases[i].X != x || Bases[i].Z != z) Revision++;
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
            ByKey.Add(key, b);
            Revision++;
            return b;
        }

        /// <summary>Mark a base fallen. Returns true if this was the last living base.</summary>
        public static bool Fallen(string key, int day)
        {
            Base b = Find(key);
            if (b == null || !b.Alive) return AliveCount == 0;
            b.Alive = false;
            b.FallenDay = day;
            Revision++;
            return AliveCount == 0;
        }

        /// <summary>
        /// Retire an old home without tombstoning its building. The building becomes
        /// ordinary city property again, so no ownerless base row remains to poison
        /// roster visibility or later saves.
        /// </summary>
        public static bool Release(string key, string owner)
        {
            Base b;
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner)
                || !ByKey.TryGetValue(key, out b) || b.Owner != owner) return false;
            b.Alive = false;
            b.FallenDay = -1;
            b.Owner = null;
            b.Structure = null;
            ByKey.Remove(key);
            Bases.Remove(b);
            Revision++;
            return true;
        }

        /// <summary>
        /// Hand a standing base to another seat after its native warehouse and work
        /// consumers accept the transfer. One base per owner still holds: the capturer's
        /// old base is retired only after that transfer succeeds.
        /// </summary>
        public static bool Capture(string key, string newOwner)
        {
            Base b = Find(key);
            if (b == null || !b.Alive || string.IsNullOrEmpty(newOwner)) return false;
            if (b.Owner == newOwner) return false;
            return b.Structure != null && NetTreasury.TransferStructure(b.Structure, b.Owner, newOwner, delegate {
                for (int i = 0; i < Bases.Count; i++)
                    if (Bases[i].Owner == newOwner && Bases[i].Key != key && Bases[i].Alive)
                    {
                        Bases[i].Alive = false;
                        Bases[i].FallenDay = -1;      // moved, not destroyed
                    }
                b.Owner = newOwner;
                b.FallenDay = -1;                     // the world object stays where it is
                Revision++;
                NetCoop.MarkDirty();
            });
        }

        public static Base Find(string key)
        {
            Base home;
            return key != null && ByKey.TryGetValue(key, out home) ? home : null;
        }

        /// <summary>The one base belonging to an owner, if it is still standing.</summary>
        /// <summary>Which seat a structure belongs to; null when it is not a registered base.</summary>
        public static string OwnerOfStructure(object structure)
        {
            if (structure == null) return null;
            for (int i = 0; i < Bases.Count; i++)
            {
                Base b = Bases[i];
                if (b != null && b.Alive && ReferenceEquals(b.Structure, structure)) return b.Owner;
            }
            return null;
        }

        public static Base Of(string owner)
        {
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Owner == owner && Bases[i].Alive) return Bases[i];
            return null;
        }

        public static void Reset()
        {
            Bases.Clear();
            ByKey.Clear();
            _waveCounter = 0;
            Revision++;
        }

        /// <summary>
        /// A seat left the room. Its base stops counting as standing - otherwise the horde
        /// would keep attacking an empty shell forever and the "every base is gone" defeat
        /// check would never fire. The record stays so a reconnecting player can reclaim
        /// the same building and so the status line can say what happened.
        /// </summary>
        public static int Abandon(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            int n = 0;
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Owner == owner && Bases[i].Alive)
                {
                    Bases[i].Alive = false;
                    Bases[i].FallenDay = -1;   // walked away, not destroyed
                    n++;
                }
            if (n > 0) Revision++;
            return n;
        }

        /// <summary>Owners with at least one standing base, host first.</summary>
        public static List<string> AliveOwners()
        {
            List<string> list = new List<string>();
            string host = HostSeat;
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Alive && !list.Contains(Bases[i].Owner))
                {
                    if (host != null && Bases[i].Owner == host) list.Insert(0, Bases[i].Owner);
                    else list.Add(Bases[i].Owner);
                }
            return list;
        }

        /// <summary>
        /// Seat that owns the host machine. Base owners are seat ids (p0..p7) now, so the
        /// old "host" constant only survives as a save-file migration alias.
        /// </summary>
        public static string HostSeat
        {
            get
            {
                NetPeer host = NetPeerRegistry.Host;
                return host == null ? null : host.Owner;
            }
        }

        /// <summary>Move the legacy host alias onto the live host seat after a room opens.</summary>
        public static bool MigrateLegacyHostSeat(string owner)
        {
            if (string.IsNullOrEmpty(owner) || owner != HostSeat) return false;
            bool changed = false;
            for (int i = 0; i < Bases.Count; i++)
                if (Bases[i].Owner == HostOwner)
                {
                    Bases[i].Owner = owner;
                    changed = true;
                }
            if (changed) Revision++;
            return changed;
        }

        /// <summary>
        /// Which base the i-th horde group should attack.
        ///
        /// The old share-band rule divided ONE wave among every base. With eight bases a
        /// guest saw a fraction of a solo wave even after the size multiplier, so the room
        /// got easier the more people joined. Now quotas are per base: NetDifficulty
        /// multiplies the group count by the number of standing bases, and this method
        /// deals those groups round-robin, one to each base in turn. Every base receives
        /// the same pressure, and that pressure grows with the room.
        /// </summary>
        public static string TargetOwner(int index)
        {
            List<string> alive = AliveOwners();
            if (alive.Count == 0) return null;
            if (alive.Count == 1) return alive[0];

            // Round-robin over the standing seats. The rotation offset changes once per
            // wave so the same seat is not always first in line; a wave never rerolls a
            // target halfway through, because index and _waveCounter are both stable.
            int slot = ((index + _waveCounter) % alive.Count + alive.Count) % alive.Count;
            return alive[slot];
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
            public float Partial = 1f;
            public bool Horizontal;
            public float Length, Rotation;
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
                    Alive = b.Alive, FallenDay = b.FallenDay,
                    Partial = b.Partial, Horizontal = b.Horizontal, Length = b.Length, Rotation = b.Rotation
                });
            }
            return list;
        }

        /// <summary>Restore bases from a save. Live Structure references are re-bound by the
        /// host on connect; here we only restore identity, owner, place and status.</summary>
        public static void Import(List<SaveData> list)
        {
            Bases.Clear();
            ByKey.Clear();
            Revision++;
            if (list == null) return;
            Dictionary<string, Base> standing = null;
            for (int i = 0; i < list.Count; i++)
            {
                SaveData s = list[i];
                if (s == null || string.IsNullOrEmpty(s.Key) || string.IsNullOrEmpty(s.Owner)) continue;
                // A record without a usable position can never be mirrored, traded with or
                // measured, and the roster it feeds is rejected by a guest for exactly that.
                if (float.IsNaN(s.X) || float.IsInfinity(s.X) || float.IsNaN(s.Z) || float.IsInfinity(s.Z))
                {
                    ModPackLog.Warn("base record without a usable position dropped: " + s.Key);
                    continue;
                }
                Base b;
                if (!ByKey.TryGetValue(s.Key, out b))
                {
                    b = new Base { Key = s.Key, Owner = s.Owner };
                    Bases.Add(b);
                    ByKey.Add(s.Key, b);
                }
                else if (b.Owner != s.Owner) continue;
                b.X = s.X; b.Z = s.Z; b.Structure = null;
                b.Alive = s.Alive; b.FallenDay = s.FallenDay;
                b.Partial = s.Partial > 0f && s.Partial <= 1f ? s.Partial : 1f;
                b.Horizontal = s.Horizontal;
                float length = s.Length, rotation = s.Rotation;
                if (!NetBasesPatches.ValidGeometry(length, rotation)) length = rotation = 0f;
                b.Length = length; b.Rotation = rotation;
                // Historical records must never pass through Register's live-claim
                // side effects. Only a saved standing headquarters can retire another,
                // and the last standing record per owner is the one that survives.
                if (b.Alive)
                {
                    if (standing == null) standing = new Dictionary<string, Base>(StringComparer.Ordinal);
                    standing[b.Owner] = b;
                }
            }
            if (standing == null) return;
            for (int j = 0; j < Bases.Count; j++)
            {
                Base other = Bases[j];
                if (!other.Alive) continue;
                Base winner;
                if (standing.TryGetValue(other.Owner ?? "", out winner) && !ReferenceEquals(other, winner))
                {
                    other.Alive = false;
                    other.FallenDay = -1;
                }
            }
        }

        /// <summary>
        /// One entry per living seat, named - not one per side. The 1v1 wording (host /
        /// guest) lied as soon as a third player claimed a building.
        /// </summary>
        public static string Line()
        {
            if (Bases.Count == 0) return "无基地";
            List<string> owners = AliveOwners();
            if (owners.Count == 0)
            {
                for (int i = 0; i < Bases.Count; i++)
                    if (Bases[i].FallenDay >= 0)
                        return "全部失守（" + Bases.Count + " 座记录）";
                return "无基地";
            }
            string s = "";
            for (int i = 0; i < owners.Count; i++)
            {
                if (i > 0) s += " · ";
                s += NetPeerRegistry.NameOf(owners[i]) + "在";
            }
            return s + "（" + owners.Count + " 座在守）";
        }
    }
}
