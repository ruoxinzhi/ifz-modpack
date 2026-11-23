using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Turns the verified affiliation chain into the war/peace switch.
    ///
    /// Rooms start at peace. War is an explicit act between two seats, not the default
    /// state: a co-op player must not discover that they have been shooting a friend
    /// since they joined. The saved pair list therefore records WARS, not truces.
    /// Method names stay the same so the existing wire command and the host hooks do
    /// not change; SetTruce(a,b,false) means "declare war" and true means "make peace".
    ///
    ///
    /// Verified facts this class relies on (decompiled corpus):
    /// - EnemiesProvider.IsEnemy(IGroup g): a Player-fraction group asks the
    ///   OTHER group's AffiliationProvider what it thinks of Fraction.Player;
    ///   a non-player group checks its own table for the peer's fraction.
    /// - AffiliationProvider.Set(Fraction, Affiliation) is public and fires
    ///   OnAffiliationChange; Serialize/Deserialize are native (saves persist
    ///   the table for free).
    /// - CanBeTargeted/CanBeAttacked carry no faction hard-gates, and
    ///   FightSimulator reads the same chain via PlayerAffiliationProvider.
    ///
    /// The client-commanded side reuses the game's own hostile-human faction
    /// (Bandits) instead of inventing a second player colony: those groups
    /// already exist, already fight, and already save. The switch therefore
    /// only has to keep two tables in agreement:
    ///   hostile: player group sees Bandits as Hostile AND every commanded
    ///            bandit group sees Player as Hostile
    ///   truce:   both become Neutral, so the same groups stand down
    /// </summary>
    public static class NetPact
    {
        public const string CommandedFractionName = "Bandits";
        public const string SessionFile = "session.json";

        private static bool _truce;
        private static float _tide = 1f;
        private static Type _affiliationType;
        private static Type _groupType;
        private static PropertyInfo _groupFraction;
        private static PropertyInfo _groupAffiliation;
        private static MethodInfo _affSetFraction;

        public static bool Truce { get { return _truce; } }

        /// <summary>
        /// Room-level peace, derived from the pair matrix rather than from the global
        /// switch. The matrix starts empty, so a fresh room is peaceful; the HUD used to
        /// read the switch (default false) and announced 交战 to two friends who had just
        /// connected, while nothing was actually fighting.
        /// </summary>
        public static bool AtPeace { get { return WarPairs.Count == 0; } }
        public static float Tide { get { return _tide; } }

        // ------------------------------------------------------------ bind

        /// <summary>Resolve reflection handles once per session. False when absent.</summary>
        public static bool Bind()
        {
            _affiliationType = ReflectionUtil.FindType("Gameplay.Units.AffiliationProvider");
            _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
            if (_affiliationType == null || _groupType == null) return false;
            _groupFraction = _groupType.GetProperty("Fraction",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _groupAffiliation = _groupType.GetProperty("AffiliationProvider",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _affSetFraction = FindSetPair(_affiliationType);
            return _affSetFraction != null && _groupFraction != null && _groupAffiliation != null;
        }

        /// <summary>Shared with NetHost: the two-enum Set(Fraction, Affiliation) overload.</summary>
        public static MethodInfo FindSetPair(Type provider)
        {
            foreach (MethodInfo m in provider.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                ParameterInfo[] p = m.GetParameters();
                if (m.Name == "Set" && p.Length == 2 && p[0].ParameterType.IsEnum
                    && p[1].ParameterType.IsEnum)
                    return m;
            }
            return null;
        }

        // ------------------------------------------------------ the switch

        /// <summary>
        /// Set the pact for one live group pair. Uses enum-object form so both
        /// net472 (game) and net8 (host fixtures) can drive it through the
        /// injected delegates without touching Unity types.
        /// </summary>
        public static void SetPact(bool truce, PactEnv env)
        {
            _truce = truce;
            if (env != null && env.Apply != null) env.Apply(truce);
            ModPackLog.Info("pact switched: " + (truce ? "truce" : "backstab"));
        }

        public static void SetTide(float multiplier)
        {
            _tide = Math.Max(0.5f, Math.Min(3f, multiplier));
        }

        // ------------------------------------------------- pairwise relations

        /// <summary>
        /// Pairwise truce table. The shipped switch was a single global bool because there
        /// were exactly two sides; a room of N players needs "who is at peace with whom",
        /// otherwise three players cannot express "A and B are allied against C".
        ///
        /// Rooms start peaceful; only declared wars are stored. That way a co-op room
        /// needs no setup, and PvP is something you opt into with a visible button.
        /// </summary>
        private static readonly HashSet<string> WarPairs = new HashSet<string>();

        private static string PairKey(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return null;
            // Order-independent so both callers agree on one entry.
            return string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
        }

        /// <summary>True when these two seats have agreed not to fight.</summary>
        public static bool TruceBetween(string a, string b)
        {
            if (a == b) return true;                 // nobody fights themselves
            string key = PairKey(a, b);
            if (key == null) return true;            // no seat = no player war
            return !WarPairs.Contains(key);
        }

        /// <summary>Set one pair's relation. Symmetric: setting A-B sets B-A.</summary>
        public static bool SetTruce(string a, string b, bool truce)
        {
            string key = PairKey(a, b);
            if (key == null) return false;
            // false = declare war, true = make peace. The pair only exists while at war.
            bool changed = truce ? WarPairs.Remove(key) : WarPairs.Add(key);
            if (changed)
                ModPackLog.Info("pact " + a + " <-> " + b + ": "
                                + (truce ? "peace" : "war"));
            return changed;
        }

        /// <summary>Every pair that is currently at peace, for the self-check page.</summary>
        public static List<string> TrucePairs_()
        {
            List<string> list = new List<string>();
            foreach (string key in WarPairs) list.Add(key);
            return list;
        }

        /// <summary>Drop every pair involving a seat that left the room.</summary>
        public static int Forget(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            List<string> doomed = new List<string>();
            foreach (string key in WarPairs)
            {
                string[] parts = key.Split('|');
                if (parts.Length == 2 && (parts[0] == owner || parts[1] == owner))
                    doomed.Add(key);
            }
            for (int i = 0; i < doomed.Count; i++) WarPairs.Remove(doomed[i]);
            return doomed.Count;
        }

        public static int PairCount { get { return WarPairs.Count; } }

        /// <summary>
        /// The one question combat asks: may these two seats hurt each other?
        /// Empty owners (hordes, wildlife, unclaimed squads) are never players, so they
        /// stay on the vanilla faction rules and this returns false for them.
        /// </summary>
        public static bool CanFight(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (string.Equals(a, b, StringComparison.Ordinal)) return false;
            return !TruceBetween(a, b);
        }

        /// <summary>Plain words for the panel: what these two seats are to each other.</summary>
        public static string RelationLine(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return "未知";
            if (string.Equals(a, b, StringComparison.Ordinal)) return "自己";
            return TruceBetween(a, b) ? "和平" : "交战";
        }

        /// <summary>Snapshot of the table for the save file.</summary>
        public static List<string> ExportPairs()
        {
            return new List<string>(WarPairs);
        }

        /// <summary>
        /// Restore a saved table. Malformed entries are dropped rather than throwing: a
        /// hand-edited or half-written save must not keep the room from loading.
        /// </summary>
        public static int ImportPairs(List<string> pairs)
        {
            WarPairs.Clear();
            if (pairs == null) return 0;
            for (int i = 0; i < pairs.Count; i++)
            {
                string key = pairs[i];
                if (string.IsNullOrEmpty(key)) continue;
                string[] parts = key.Split('|');
                if (parts.Length != 2) continue;
                if (string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1])) continue;
                if (parts[0] == parts[1]) continue;
                WarPairs.Add(PairKey(parts[0], parts[1]));
            }
            return WarPairs.Count;
        }

        /// <summary>Reset after a run or a disconnect.</summary>
        public static void Reset()
        {
            _truce = false;
            _tide = 1f;
            WarPairs.Clear();
            _affiliationType = null;
            _groupType = null;
            _groupFraction = null;
            _groupAffiliation = null;
            _affSetFraction = null;
        }

        // -------------------------------------------------- session paper

        /// <summary>
        /// The save-side companion record. The game's own save already contains
        /// both factions (they are real groups in the host world); this paper
        /// only records who was connected and under which mod build, so a
        /// mismatched rebuild cannot silently fork the world.
        /// </summary>
        public static void WriteSessionPaper(string directory, SessionPaper paper)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                Directory.CreateDirectory(directory);
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(paper,
                    Newtonsoft.Json.Formatting.Indented);
                File.WriteAllText(Path.Combine(directory, SessionFile), json, Encoding.UTF8);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("session paper failed: " + e.Message);
            }
        }

        public static SessionPaper ReadSessionPaper(string directory)
        {
            try
            {
                string path = Path.Combine(directory ?? "", SessionFile);
                if (!File.Exists(path)) return null;
                return Newtonsoft.Json.JsonConvert.DeserializeObject<SessionPaper>(
                    File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception e)
            {
                ModPackLog.Warn("session paper unreadable: " + e.Message);
                return null;
            }
        }
    }

    /// <summary>Delegate bundle for the pact switch; keeps NetPact Unity-free.</summary>
    public sealed class PactEnv
    {
        /// <summary>Apply the truce state to the live affiliation tables.</summary>
        public Action<bool> Apply;
    }

    /// <summary>Who was in the room when this save was written.</summary>
    public sealed class SessionPaper
    {
        public string SavedAt;
        public string ModVersion;
        public string HostName;
        public string ClientName;
        public string CommandedFraction;
        public bool TruceAtSave;
        public float TideAtSave;
    }
}
