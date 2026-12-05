using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player-versus-player, built on the game's own hostility check.
    ///
    /// Verified chain (corpus): every player squad is Fraction.Player, and
    /// EnemiesProvider.IsEnemy(IGroup g) answers "do I consider g an enemy" by asking the
    /// other side's AffiliationProvider what it thinks of Fraction.Player. Two player
    /// squads therefore always read each other as friendly, and no amount of faction
    /// fiddling changes that without breaking the NPC tables.
    ///
    /// So the seat decides: if both groups belong to seated players, the seats differ and
    /// the pair is not at peace, this group IS an enemy. Everything downstream - target
    /// acquisition, CanBeTargeted (which asks the same provider), the fight simulator -
    /// then behaves exactly like it does against bandits. No second combat system.
    ///
    /// Raiding is the other half: standing a squad next to somebody else's base moves a
    /// slice of their stock into yours, once a game minute. It is deliberately slow and
    /// visible - a raid is a decision both players can see and answer, not a silent drain.
    /// </summary>
    public static class NetPvp
    {
        private const string HarmonyId = "ifz.modpack.pvp";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;

        /// <summary>Seats fight each other unless a truce says otherwise.</summary>
        public static bool Enabled = true;
        /// <summary>How close a squad has to stand to loot a base, in metres.</summary>
        public static float RaidRadius = 120f;
        /// <summary>One loot tick per game minute.</summary>
        public static float IntervalSec = 60f;
        /// <summary>Share of each resource taken per tick.</summary>
        public static float Share = 0.03f;
        /// <summary>Ceiling for one tick, so a rich base is not emptied in one go.</summary>
        public static float MaxPerTick = 200f;

        private static Type _providerType;
        private static MethodInfo _isEnemyGroup;
        private static FieldInfo _groupField;      // EnemiesProvider._group
        private static float _lastRaid = -1f;

        /// <summary>Called with (raider, victim, loot) after a successful raid tick.</summary>
        public static Action<string, string, Dictionary<string, float>> OnRaid;
        /// <summary>
        /// Where group states come from. Host: a live world scan. Guest: the mirrored
        /// table. Injected so this file stays Unity-free and the tests can hand in a list.
        /// </summary>
        public static Func<List<GroupState>> Snapshot;
        public static int RaidsDone { get; private set; }
        public static int HostilityOverrides { get; private set; }

        public static bool Applied { get { return _applied; } }
        public static int HookCount { get; private set; }

        // ------------------------------------------------------------- patching

        public static bool Bind()
        {
            try
            {
                _providerType = ReflectionUtil.FindType("Gameplay.Units.EnemiesProvider");
                if (_providerType == null) return false;
                MethodInfo[] all = _providerType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Name != "IsEnemy") continue;
                    ParameterInfo[] p = all[i].GetParameters();
                    if (p.Length != 1) continue;
                    if (p[0].ParameterType.Name != "IGroup") continue;
                    _isEnemyGroup = all[i];
                    break;
                }
                _groupField = _providerType.GetField("_group",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                return _isEnemyGroup != null && _groupField != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pvp bind failed: " + e.Message);
                return false;
            }
        }

        public static int Apply()
        {
            RemoveAll();
            if (!Bind()) return 0;
            int applied = 0;
            try
            {
                Harmony.Patch(_isEnemyGroup, new HarmonyMethod(typeof(NetPvp)
                    .GetMethod("IsEnemyPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }
            catch (Exception e) { ModPackLog.Warn("pvp patch failed: " + e.Message); }
            HookCount = applied;
            _applied = applied > 0;
            ModPackLog.Info("pvp layer armed | hooks=" + applied
                            + (Enabled ? " | seats are hostile unless truce" : " | disabled"));
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = false;
            HookCount = 0;
            _lastRaid = -1f;
        }

        /// <summary>
        /// Prefix on EnemiesProvider.IsEnemy(IGroup). Only overrides the answer when both
        /// sides are player squads of different, non-peaceful seats; every other call -
        /// hordes, wildlife, NPC factions - falls through to the game's own rule.
        /// </summary>
        public static bool IsEnemyPrefix(object __instance, object g, ref bool __result)
        {
            try
            {
                if (!Enabled || __instance == null || g == null) return true;
                object self = _groupField.GetValue(__instance);
                string mine = NetCoop.OwnerOfGroup(self);
                if (mine == null) return true;
                string theirs = NetCoop.OwnerOfGroup(g);
                if (theirs == null || string.Equals(mine, theirs, StringComparison.Ordinal)) return true;
                if (!NetPact.CanFight(mine, theirs)) return true;   // truce: vanilla says friendly
                __result = true;
                HostilityOverrides++;
                return false;
            }
            catch (Exception)
            {
                return true;   // never break the vanilla answer on a bad read
            }
        }

        // ------------------------------------------------------------- raiding

        public static void Reset()
        {
            _lastRaid = -1f;
            RaidsDone = 0;
            HostilityOverrides = 0;
        }

        /// <summary>
        /// One loot pass, driven by the host clock. Uses the rewind guard the rest of the
        /// mod uses: a load writes the clock back to zero, and looting on that jump would
        /// pay every raider a free tick.
        /// </summary>
        public static int Tick(float now)
        {
            if (!Enabled) return 0;
            // Nothing to raid without a second seat. Skipping here also keeps the world
            // scan out of a single-player session entirely.
            if (NetPeerRegistry.ActiveCount < 2) return 0;
            if (now <= 0f) { _lastRaid = now; return 0; }
            if (_lastRaid < 0f) { _lastRaid = now; return 0; }
            if (now < _lastRaid) { _lastRaid = now; return 0; }        // F-008
            if (now - _lastRaid < IntervalSec) return 0;
            _lastRaid = now;

            List<NetBases.Base> bases = AliveBases();
            if (bases.Count == 0) return 0;
            List<GroupState> groups = Groups();
            if (groups.Count == 0) return 0;

            int raids = 0;
            var paid = new HashSet<string>();
            for (int b = 0; b < bases.Count; b++)
            {
                NetBases.Base victim = bases[b];
                for (int i = 0; i < groups.Count; i++)
                {
                    GroupState g = groups[i];
                    if (g == null || g.Members <= 0) continue;
                    string raider = NetCoop.OwnerOfSquad(g.Handle);
                    if (raider == null || raider == victim.Owner) continue;
                    if (paid.Contains(raider)) continue;
                    if (!NetPact.CanFight(raider, victim.Owner)) continue;
                    float dx = g.X - victim.X;
                    float dz = g.Z - victim.Z;
                    if (dx * dx + dz * dz > RaidRadius * RaidRadius) continue;

                    Dictionary<string, float> loot =
                        NetCoop.Transfer(victim.Owner, raider, Share, MaxPerTick);
                    if (loot.Count == 0) continue;
                    paid.Add(raider);
                    raids++;
                    RaidsDone++;
                    Report(raider, victim.Owner, loot);
                }
            }
            return raids;
        }

        private static void Report(string raider, string victim, Dictionary<string, float> loot)
        {
            ModPackLog.Info("raid: " + raider + " took from " + victim
                            + " resources=" + loot.Count);
            Action<string, string, Dictionary<string, float>> h = OnRaid;
            if (h == null) return;
            try { h(raider, victim, loot); }
            catch (Exception e) { ModPackLog.Warn("raid notice: " + e.Message); }
        }

        private static List<GroupState> Groups()
        {
            Func<List<GroupState>> f = Snapshot;
            List<GroupState> list = f == null ? null : f();
            return list ?? new List<GroupState>();
        }

        private static List<NetBases.Base> AliveBases()
        {
            var list = new List<NetBases.Base>();
            IReadOnlyList<NetBases.Base> all = NetBases.All;
            for (int i = 0; i < all.Count; i++)
                if (all[i] != null && all[i].Alive) list.Add(all[i]);
            return list;
        }

        // ------------------------------------------------------- attack helpers

        /// <summary>One squad and one target, both as host handles.</summary>
        public struct Pair
        {
            public int Mine;
            public int Theirs;
            public string EnemyOwner;
            public float Distance;
        }

        /// <summary>
        /// Nearest (my squad, enemy squad) pair for a seat. The pause-menu button uses it
        /// so a player does not have to select a squad before picking a fight - the native
        /// selection path only ever builds move orders.
        /// </summary>
        public static bool TryFindTarget(string owner, out Pair pair)
        {
            pair = new Pair();
            if (string.IsNullOrEmpty(owner)) return false;
            List<GroupState> groups = Groups();
            bool found = false;
            float best = float.MaxValue;
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState mine = groups[i];
                if (!string.Equals(NetCoop.OwnerOfSquad(mine.Handle), owner, StringComparison.Ordinal))
                    continue;
                for (int j = 0; j < groups.Count; j++)
                {
                    GroupState theirs = groups[j];
                    if (theirs.Handle == mine.Handle) continue;
                    string enemy = NetCoop.OwnerOfSquad(theirs.Handle);
                    if (enemy == null || enemy == owner) continue;
                    if (!NetPact.CanFight(owner, enemy)) continue;
                    float dx = mine.X - theirs.X;
                    float dz = mine.Z - theirs.Z;
                    float d = dx * dx + dz * dz;
                    if (d >= best) continue;
                    best = d;
                    pair = new Pair
                    {
                        Mine = mine.Handle,
                        Theirs = theirs.Handle,
                        EnemyOwner = enemy,
                        Distance = (float)Math.Sqrt(d)
                    };
                    found = true;
                }
            }
            return found;
        }

        /// <summary>
        /// Walk-to-raid: my nearest squad and the enemy base it should stand next to. The
        /// loot itself is tick-based, so the order is a move, not a drain - both players
        /// can see the squad coming.
        /// </summary>
        public static bool TryFindRaidTarget(string owner, out int handle, out float x, out float z)
        {
            handle = 0;
            x = z = 0f;
            if (string.IsNullOrEmpty(owner)) return false;
            List<GroupState> groups = Groups();
            float best = float.MaxValue;
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState mine = groups[i];
                if (!string.Equals(NetCoop.OwnerOfSquad(mine.Handle), owner, StringComparison.Ordinal))
                    continue;
                for (int b = 0; b < NetBases.All.Count; b++)
                {
                    NetBases.Base bs = NetBases.All[b];
                    if (bs == null || !bs.Alive || bs.Owner == owner) continue;
                    if (!NetPact.CanFight(owner, bs.Owner)) continue;
                    float dx = mine.X - bs.X;
                    float dz = mine.Z - bs.Z;
                    float d = dx * dx + dz * dz;
                    if (d >= best) continue;
                    best = d;
                    handle = mine.Handle;
                    x = bs.X;
                    z = bs.Z;
                }
            }
            return handle != 0;
        }

        /// <summary>Raid target: the nearest enemy base to one of my squads.</summary>
        public static string NearestEnemyBase(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            List<GroupState> groups = Groups();
            string best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < groups.Count; i++)
            {
                if (!string.Equals(NetCoop.OwnerOfSquad(groups[i].Handle), owner, StringComparison.Ordinal))
                    continue;
                for (int b = 0; b < NetBases.All.Count; b++)
                {
                    NetBases.Base bs = NetBases.All[b];
                    if (bs == null || !bs.Alive || bs.Owner == owner) continue;
                    if (!NetPact.CanFight(owner, bs.Owner)) continue;
                    float dx = groups[i].X - bs.X;
                    float dz = groups[i].Z - bs.Z;
                    float d = dx * dx + dz * dz;
                    if (d < bestD) { bestD = d; best = bs.Owner; }
                }
            }
            return best;
        }
    }
}
