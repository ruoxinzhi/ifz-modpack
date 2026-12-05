using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// War aims: standing on somebody else's headquarters long enough takes it.
    ///
    /// Raiding moves stock; capturing moves the map. A room where the only PvP verb is
    /// "annoy their stockroom" has no climax, so this adds one: hold the ground for five
    /// minutes with the defender not at peace with you, and their base becomes yours. The
    /// defender can break the attempt simply by showing up - the pressure resets the moment
    /// no enemy squad is standing there.
    ///
    /// Positions come from the authoritative squad snapshot. Captures change ownership
    /// only after the existing native building and its consumers accept the new purse.
    /// </summary>
    public static class NetWar
    {
        public const float CaptureRadius = 70f;
        public const float CaptureSeconds = 300f;

        private static readonly Dictionary<string, float> Pressure = new Dictionary<string, float>();
        private static readonly Dictionary<string, string> Attackers = new Dictionary<string, string>();
        private static readonly Dictionary<string, int> Score = new Dictionary<string, int>();

        public static Func<List<GroupState>> Snapshot;
        /// <summary>(baseKey, newOwner, oldOwner)</summary>
        public static Action<string, string, string> OnCapture;
        public static Action<string, int> OnScore;

        public static int Captures { get; private set; }
        public static bool HasSaveState { get { return Captures > 0 || Score.Count > 0; } }

        public sealed class SaveData
        {
            public Dictionary<string, int> Scores;
            public int Captures;
        }

        public static SaveData Export()
        {
            return new SaveData { Scores = new Dictionary<string, int>(Score), Captures = Captures };
        }

        public static void Import(SaveData paper)
        {
            Reset();
            if (paper == null) return;
            if (paper.Captures < 0) throw new System.IO.InvalidDataException("Invalid capture total");
            if (paper.Scores != null)
            {
                foreach (KeyValuePair<string, int> entry in paper.Scores)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value < 0)
                        throw new System.IO.InvalidDataException("Invalid war score");
                }
                foreach (KeyValuePair<string, int> entry in paper.Scores) Score.Add(entry.Key, entry.Value);
            }
            Captures = paper.Captures;
        }

        public static void Reset()
        {
            Pressure.Clear();
            Attackers.Clear();
            Score.Clear();
            Captures = 0;
        }

        public static int ScoreOf(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            int n;
            return Score.TryGetValue(owner, out n) ? n : 0;
        }

        /// <summary>Points for a hostile act. Raids and ambushes feed this.</summary>
        public static void Award(string owner, int points)
        {
            if (string.IsNullOrEmpty(owner) || points <= 0) return;
            Score[owner] = ScoreOf(owner) + points;
            Action<string, int> h = OnScore;
            if (h != null)
            {
                try { h(owner, points); } catch (Exception) { }
            }
        }

        public static string ScoreLine()
        {
            if (Score.Count == 0) return "战功：还没有人动手";
            var owners = new List<string>(Score.Keys);
            owners.Sort(delegate(string a, string b) { return ScoreOf(b).CompareTo(ScoreOf(a)); });
            string s = "";
            for (int i = 0; i < owners.Count && i < 4; i++)
            {
                if (i > 0) s += " · ";
                s += NetPeerRegistry.NameOf(owners[i]) + " " + ScoreOf(owners[i]);
            }
            return "战功：" + s;
        }

        /// <summary>Progress of the current attempt on one base, for the panel.</summary>
        public static float PressureOn(string baseKey)
        {
            float v;
            return Pressure.TryGetValue(baseKey ?? "", out v) ? v : 0f;
        }

        public static string AttackerOn(string baseKey)
        {
            string who;
            return Attackers.TryGetValue(baseKey ?? "", out who) ? who : "";
        }

        /// <summary>One persistent line: either "you are besieging X" or "X is at your gate".
        /// The number matters - a progress bar with no number still leaves the player guessing.</summary>
        public static string SiegeLine(string owner)
        {
            IReadOnlyList<NetBases.Base> bases = NetBases.All;
            for (int i = 0; i < bases.Count; i++)
            {
                NetBases.Base b = bases[i];
                if (b == null || !b.Alive) continue;
                string attacker = AttackerOn(b.Key);
                float p = PressureOn(b.Key);
                if (string.IsNullOrEmpty(attacker) || p <= 0f) continue;
                if (string.Equals(b.Owner, owner, StringComparison.Ordinal))
                    return "你正被 " + NetPeerRegistry.NameOf(attacker) + " 围攻："
                           + p.ToString("0") + "/" + CaptureSeconds.ToString("0") + " 秒";
                if (string.Equals(attacker, owner, StringComparison.Ordinal))
                    return "你正在围攻 " + NetPeerRegistry.NameOf(b.Owner) + "："
                           + p.ToString("0") + "/" + CaptureSeconds.ToString("0") + " 秒";
            }
            return "";
        }

        /// <summary>
        /// dt in seconds, called every host tick. Only bases that somebody is actually
        /// standing on accumulate pressure; everyone else's decays back to zero.
        /// </summary>
        public static int Tick(float dt)
        {
            if (dt <= 0f) return 0;
            if (NetPact.AtPeace)
            {
                NetCoop.PruneControlled();
                Pressure.Clear();
                Attackers.Clear();
                return 0;
            }
            List<GroupState> groups = Groups();
            IReadOnlyList<NetBases.Base> bases = NetBases.All;
            int captures = 0;
            for (int b = 0; b < bases.Count; b++)
            {
                NetBases.Base target = bases[b];
                if (target == null || !target.Alive) continue;
                string key = target.Key;
                string holder;
                if (!AdvanceSiege(key, target.Owner, target.X, target.Z, groups, dt, out holder)) continue;
                ClearSiege(key);
                string oldOwner = target.Owner;
                if (!NetBases.Capture(key, holder)) continue;
                Captures++;
                Award(holder, 50);
                ModPackLog.Info("base captured: " + key + " -> " + holder);
                Action<string, string, string> h = OnCapture;
                if (h != null)
                {
                    try { h(key, holder, oldOwner); }
                    catch (Exception e) { ModPackLog.Warn("capture notice: " + e.Message); }
                }
                captures++;
            }
            captures += TickControlledStructures(groups, dt);
            return captures;
        }

        private static int TickControlledStructures(List<GroupState> groups, float dt)
        {
            int captures = 0;
            IReadOnlyList<NetCoop.ControlledStructureView> structures = NetCoop.ControlledStructures;
            for (int s = 0; s < structures.Count; s++)
            {
                NetCoop.ControlledStructureView target = structures[s];
                if (target == null || string.IsNullOrEmpty(target.Owner)) continue;
                string key = target.Key;
                string holder;
                if (!AdvanceSiege(key, target.Owner, target.X, target.Z, groups, dt, out holder)) continue;
                ClearSiege(key);
                string oldOwner = target.Owner;
                if (!NetCoop.TransferControlledStructure(key, holder)) continue;
                Captures++;
                Award(holder, 50);
                Action<string, string, string> h = OnCapture;
                if (h != null)
                {
                    try { h(key, holder, oldOwner); }
                    catch (Exception e) { ModPackLog.Warn("structure capture notice: " + e.Message); }
                }
                captures++;
            }
            return captures;
        }

        private static bool AdvanceSiege(string key, string targetOwner, float x, float z,
            List<GroupState> groups, float dt, out string holder)
        {
            string previous = AttackerOn(key);
            holder = null;
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState group = groups[i];
                if (group == null || group.Members <= 0) continue;
                float dx = group.X - x, dz = group.Z - z;
                if (dx * dx + dz * dz > CaptureRadius * CaptureRadius) continue;
                string owner = NetCoop.OwnerOfSquad(group.Handle);
                if (owner == targetOwner || NetPact.AreAllied(owner, targetOwner))
                {
                    ClearSiege(key);
                    holder = null;
                    return false;
                }
                if (!NetPact.CanFight(owner, targetOwner)) continue;
                // Keep an existing besieger while present, independent of snapshot order.
                if (holder == null || owner == previous
                    || (holder != previous && string.CompareOrdinal(owner, holder) < 0)) holder = owner;
            }
            if (holder == null)
            {
                ClearSiege(key);
                return false;
            }
            float now = (holder == previous ? PressureOn(key) : 0f) + dt;
            Pressure[key] = now;
            Attackers[key] = holder;
            return now >= CaptureSeconds;
        }

        private static void ClearSiege(string key)
        {
            Pressure.Remove(key);
            Attackers.Remove(key);
        }

        private static List<GroupState> Groups()
        {
            Func<List<GroupState>> f = Snapshot;
            List<GroupState> list = f == null ? null : f();
            return list ?? new List<GroupState>();
        }
    }
}
