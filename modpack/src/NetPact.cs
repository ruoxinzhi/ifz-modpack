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
        public static int RelationRevision { get; private set; }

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
            if (float.IsNaN(multiplier) || float.IsInfinity(multiplier)) return;
            float next = Math.Max(0.5f, Math.Min(3f, multiplier));
            if (_tide == next) return;
            _tide = next;
            NetCoop.MarkDirty();
        }

        /// <summary>Restore an authoritative snapshot without creating a local edit.</summary>
        public static void RestoreTide(float multiplier)
        {
            _tide = float.IsNaN(multiplier) || float.IsInfinity(multiplier)
                ? 1f : Math.Max(0.5f, Math.Min(3f, multiplier));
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
        private static readonly HashSet<string> AlliancePairs = new HashSet<string>();
        private static readonly HashSet<string> AllianceOffers = new HashSet<string>();
        private static readonly Dictionary<string, int> Components = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly List<HashSet<string>> ComponentMembers = new List<HashSet<string>>();
        private static readonly HashSet<long> ComponentWars = new HashSet<long>();
        private static bool _relationsDirty = true;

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
            return !CanFight(a, b);
        }

        /// <summary>Set one pair's relation. Symmetric: setting A-B sets B-A.</summary>
        public static bool SetTruce(string a, string b, bool truce)
        {
            string key = PairKey(a, b);
            if (key == null) return false;
            // false = declare war, true = make peace. A peace request applies to the
            // whole allied coalition: if A and B are allies, ending B's war with C
            // must also end A's copy of that war, otherwise the alliance would still
            // drag both sides into combat.
            bool changed = false;
            if (truce)
            {
                HashSet<string> left = Coalition(a);
                HashSet<string> right = Coalition(b);
                foreach (string x in left)
                    foreach (string y in right)
                        changed |= WarPairs.Remove(PairKey(x, y));
            }
            else
            {
                if (AreAllied(a, b)) return false;
                changed = WarPairs.Add(key);
            }
            if (changed)
            {
                _relationsDirty = true;
                RelationRevision++;
                NetCoop.MarkDirty();
                ModPackLog.Info("pact " + a + " <-> " + b + ": "
                                + (truce ? "peace" : "war"));
            }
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
            if (doomed.Count > 0) { _relationsDirty = true; RelationRevision++; NetCoop.MarkDirty(); }
            return doomed.Count + LeaveAlliance(owner);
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
            EnsureRelations();
            int left, right;
            return Components.TryGetValue(a, out left) && Components.TryGetValue(b, out right)
                && ComponentWars.Contains(ComponentPair(left, right));
        }

        /// <summary>Allies are explicit bilateral agreements, not the default room peace.</summary>
        public static bool AreAllied(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == b) return false;
            EnsureRelations();
            int left, right;
            return Components.TryGetValue(a, out left) && Components.TryGetValue(b, out right) && left == right;
        }

        private static bool IsActiveSeat(string owner)
        {
            NetPeer peer = NetPeerRegistry.Of(owner);
            return peer != null && peer.Active;
        }

        public static string TryOfferAlliance(string from, string to)
        {
            if (!IsActiveSeat(from) || !IsActiveSeat(to)) return "Seat unavailable";
            string offer = DirectedPair(from, to);
            if (offer == null) return "不能向自己发出同盟邀请";
            if (NetPeerRegistry.Of(from) == null || NetPeerRegistry.Of(to) == null) return "玩家不在房间记录中";
            if (AreAllied(from, to)) return "你们已经结盟";
            if (CanFight(from, to)) return "交战中不能结盟，请先停战";
            bool changed = AllianceOffers.Remove(DirectedPair(to, from));
            changed |= AllianceOffers.Add(offer);
            if (changed) NetCoop.MarkDirty();
            ModPackLog.Info("alliance offered: " + from + " -> " + to);
            return null;
        }

        public static string TryAcceptAlliance(string recipient, string from)
        {
            if (!IsActiveSeat(from) || !IsActiveSeat(recipient)) return "Seat unavailable";
            string offer = DirectedPair(from, recipient);
            if (offer == null || !AllianceOffers.Contains(offer)) return "没有来自该玩家的有效邀请";
            if (NetPeerRegistry.Of(from) == null || NetPeerRegistry.Of(recipient) == null) return "玩家不在房间记录中";
            if (CanFight(from, recipient)) return "交战中不能结盟，请先停战";
            AllianceOffers.Remove(offer);
            AlliancePairs.Add(PairKey(from, recipient));
            _relationsDirty = true;
            RelationRevision++;
            NetCoop.MarkDirty();
            ModPackLog.Info("alliance accepted: " + from + " <-> " + recipient);
            return null;
        }

        public static bool HasAllianceOffer(string from, string to)
        {
            string key = DirectedPair(from, to);
            return key != null && AllianceOffers.Contains(key);
        }

        public static List<string> IncomingAllianceOffers(string recipient)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrEmpty(recipient)) return result;
            foreach (string offer in AllianceOffers)
            {
                string[] parts = offer.Split('>');
                if (parts.Length == 2 && parts[1] == recipient) result.Add(parts[0]);
            }
            return result;
        }

        public static int LeaveAlliance(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            List<string> remove = new List<string>();
            int removed = 0;
            foreach (string key in AlliancePairs)
            {
                string[] parts = key.Split('|');
                if (parts.Length == 2 && (parts[0] == owner || parts[1] == owner)) remove.Add(key);
            }
            foreach (string key in remove) AlliancePairs.Remove(key);
            removed += remove.Count;
            remove.Clear();
            foreach (string key in AllianceOffers)
            {
                string[] parts = key.Split('>');
                if (parts.Length == 2 && (parts[0] == owner || parts[1] == owner)) remove.Add(key);
            }
            foreach (string key in remove) AllianceOffers.Remove(key);
            removed += remove.Count;
            if (removed > 0) { _relationsDirty = true; RelationRevision++; NetCoop.MarkDirty(); }
            return removed;
        }

        private static string DirectedPair(string from, string to)
        {
            return string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || from == to
                ? null : from + ">" + to;
        }

        private static HashSet<string> Coalition(string owner)
        {
            EnsureRelations();
            int component;
            return Components.TryGetValue(owner, out component) ? ComponentMembers[component]
                : new HashSet<string>(StringComparer.Ordinal) { owner };
        }

        private static long ComponentPair(int left, int right)
        {
            return left <= right ? ((long)left << 32) | (uint)right : ((long)right << 32) | (uint)left;
        }

        // Native target acquisition asks these relations for every nearby group. Build the
        // coalition graph once per edit instead of splitting every historical edge per query.
        private static void EnsureRelations()
        {
            if (!_relationsDirty) return;
            Components.Clear(); ComponentMembers.Clear(); ComponentWars.Clear();
            var graph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string key in AlliancePairs)
            {
                string[] parts = key.Split('|');
                if (parts.Length != 2) continue;
                Neighbors(graph, parts[0]).Add(parts[1]);
                Neighbors(graph, parts[1]).Add(parts[0]);
            }
            var wars = new List<string[]>();
            foreach (string key in WarPairs)
            {
                string[] parts = key.Split('|');
                if (parts.Length != 2) continue;
                Neighbors(graph, parts[0]); Neighbors(graph, parts[1]); wars.Add(parts);
            }
            var pending = new Stack<string>();
            foreach (string owner in graph.Keys)
            {
                if (Components.ContainsKey(owner)) continue;
                int component = ComponentMembers.Count;
                var members = new HashSet<string>(StringComparer.Ordinal);
                ComponentMembers.Add(members); Components.Add(owner, component); pending.Push(owner);
                while (pending.Count > 0)
                {
                    string current = pending.Pop(); members.Add(current);
                    foreach (string neighbor in graph[current])
                    {
                        if (Components.ContainsKey(neighbor)) continue;
                        Components.Add(neighbor, component); pending.Push(neighbor);
                    }
                }
            }
            foreach (string[] war in wars)
                ComponentWars.Add(ComponentPair(Components[war[0]], Components[war[1]]));
            _relationsDirty = false;
        }

        private static List<string> Neighbors(Dictionary<string, List<string>> graph, string owner)
        {
            List<string> result;
            if (!graph.TryGetValue(owner, out result)) { result = new List<string>(); graph.Add(owner, result); }
            return result;
        }

        public static List<string> ExportAlliances() { return new List<string>(AlliancePairs); }
        public static List<string> ExportAllianceOffers() { return new List<string>(AllianceOffers); }

        public static int ImportAlliances(List<string> alliances, List<string> offers)
        {
            RelationRevision++;
            AlliancePairs.Clear(); AllianceOffers.Clear();
            _relationsDirty = true;
            if (alliances != null)
                foreach (string pair in alliances) if (ValidPair(pair)) AlliancePairs.Add(PairKey(pair.Split('|')[0], pair.Split('|')[1]));
            if (offers != null)
                foreach (string offer in offers) if (ValidDirectedPair(offer)) AllianceOffers.Add(offer);
            return AlliancePairs.Count;
        }

        private static bool ValidPair(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            string[] parts = key.Split('|');
            return parts.Length == 2 && !string.IsNullOrEmpty(parts[0])
                && !string.IsNullOrEmpty(parts[1]) && parts[0] != parts[1];
        }

        private static bool ValidDirectedPair(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            string[] parts = key.Split('>');
            return parts.Length == 2 && !string.IsNullOrEmpty(parts[0])
                && !string.IsNullOrEmpty(parts[1]) && parts[0] != parts[1];
        }

        /// <summary>Plain words for the panel: what these two seats are to each other.</summary>
        public static string RelationLine(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return "未知";
            if (string.Equals(a, b, StringComparison.Ordinal)) return "自己";
            if (AreAllied(a, b)) return "同盟";
            return CanFight(a, b) ? "交战" : "和平";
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
            RelationRevision++;
            WarPairs.Clear();
            AlliancePairs.Clear();
            AllianceOffers.Clear();
            _relationsDirty = true;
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
            RelationRevision++;
            _truce = false;
            _tide = 1f;
            WarPairs.Clear();
            AlliancePairs.Clear();
            AllianceOffers.Clear();
            Components.Clear(); ComponentMembers.Clear(); ComponentWars.Clear(); _relationsDirty = true;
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
