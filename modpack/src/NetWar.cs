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
    /// Everything is derived from positions we already stream, and the capture itself is a
    /// single ownership change in the base registry, so nothing about the native HQ object
    /// has to be rebuilt.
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
            List<GroupState> groups = Groups();
            IReadOnlyList<NetBases.Base> bases = NetBases.All;
            int captures = 0;
            for (int b = 0; b < bases.Count; b++)
            {
                NetBases.Base target = bases[b];
                if (target == null || !target.Alive) continue;
                string key = target.Key;
                string holder = null;
                for (int i = 0; i < groups.Count; i++)
                {
                    GroupState g = groups[i];
                    if (g.Members <= 0) continue;
                    string attacker = NetCoop.OwnerOfSquad(g.Handle);
                    if (attacker == null || attacker == target.Owner) continue;
                    if (!NetPact.CanFight(attacker, target.Owner)) continue;
                    float dx = g.X - target.X;
                    float dz = g.Z - target.Z;
                    if (dx * dx + dz * dz > CaptureRadius * CaptureRadius) continue;
                    holder = attacker;
                    break;
                }
                if (holder == null)
                {
                    // Contested or abandoned: an interrupted siege loses its progress.
                    if (Pressure.ContainsKey(key)) Pressure[key] = 0f;
                    if (Attackers.ContainsKey(key)) Attackers.Remove(key);
                    continue;
                }
                float was = PressureOn(key);
                float now = was + dt;
                Pressure[key] = now;
                Attackers[key] = holder;
                if (now < CaptureSeconds) continue;
                Pressure[key] = 0f;
                Attackers.Remove(key);
                if (!NetBases.Capture(key, holder)) continue;
                Captures++;
                Award(holder, 50);
                ModPackLog.Info("base captured: " + key + " -> " + holder);
                Action<string, string, string> h = OnCapture;
                if (h != null)
                {
                    try { h(key, holder, target.Owner); }
                    catch (Exception e) { ModPackLog.Warn("capture notice: " + e.Message); }
                }
                captures++;
            }
            return captures;
        }

        private static List<GroupState> Groups()
        {
            Func<List<GroupState>> f = Snapshot;
            List<GroupState> list = f == null ? null : f();
            return list ?? new List<GroupState>();
        }
    }
}
