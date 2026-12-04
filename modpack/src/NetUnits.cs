using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>One person's authoritative position, as the host sees it.</summary>
    public sealed class UnitState
    {
        public string Id;      // Character.Id - stable across a shared save
        public float X, Z;
        public string Owner;   // seat this person's squad belongs to (null = NPC / horde)
        public string Info = "";
        public bool Soldier;
    }

    /// <summary>
    /// Makes the guest show the host's people instead of its own drifting ones.
    ///
    /// Verified surfaces (corpus):
    ///   Character.Id => _characterInfo.CharacterId      (Character.cs:499)
    ///   Character.Position / transform.position
    ///   CitizensController.Citizens => List&lt;Character&gt;  (CitizensController.cs:76)
    ///   WorkersController.Workers  => IReadOnlyList&lt;Character&gt; (WorkersController.cs:71)
    ///
    /// The guest looks each reported id up in its own world - both machines loaded the
    /// same save, so the same person has the same id - and writes that person's
    /// position. No look-alike copies, no duplicate bodies: the same individual moves
    /// on both screens.
    ///
    /// Bandwidth is bounded: the host sends at most MaxPerTick people per tick, walking
    /// the roster in a ring, so moving people are sampled frequently while unchanged
    /// people need only a periodic correction.
    /// </summary>
    public static class NetUnits
    {
        /// <summary>Maximum people examined and sent per normal poll.</summary>
        public static int MaxPerTick = 400;

        private static Type _characterType;
        private static PropertyInfo _id;           // Character.Id
        private static PropertyInfo _position;     // Character.Position (Vector3)
        private static PropertyInfo _transform;
        private static PropertyInfo _citizens;     // CitizensController.Citizens
        private static PropertyInfo _workers;      // WorkersController.Workers
        private static bool _bound;
        private static string _why = "not bound";

        private static readonly Dictionary<string, object> Index = new Dictionary<string, object>();
        private static readonly Dictionary<string, float> Definitions = new Dictionary<string, float>();
        private static readonly Dictionary<string, UnitState> LastSentState = new Dictionary<string, UnitState>();
        private static readonly Dictionary<string, float> LastSentAt = new Dictionary<string, float>();
        private static readonly Dictionary<string, UnitState> Pending = new Dictionary<string, UnitState>();
        private static readonly Dictionary<string, bool> Roles = new Dictionary<string, bool>();
        private static readonly List<object> RosterCache = new List<object>();
        private static readonly List<object> CombatRosterCache = new List<object>();
        private static readonly List<object> GatherCache = new List<object>();
        private static readonly HashSet<object> RosterSeen = new HashSet<object>();
        private static Type _enemyGroupsControllerType;
        private static Type _squadsControllerType;
        private static Type _groupType;
        private static PropertyInfo _enemyGroups;
        private static PropertyInfo _squads;
        private static PropertyInfo _groupCharacters;
        private static float _rosterCacheAt = -999f;
        private static bool _rosterCacheReady;
        private static int _rosterRefreshes;
        public static Func<UnitState, object> Spawn;
        private static int _cursor;
        private static int _driven;
        private static int _missing;

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }
        public static int Driven { get { return _driven; } }
        public static int Missing { get { return _missing; } }
        public static int Indexed { get { return Index.Count; } }
        public static int RosterRefreshes { get { return _rosterRefreshes; } }
        public const float RosterCacheIntervalSeconds = 0.5f;
        public const float DefinitionRefreshSeconds = 15f;
        public const float PositionRefreshSeconds = 5f;

        public static bool ShouldRefreshRosterCache(float now, float last, float interval, bool force)
        {
            if (force || last < 0f || now < last) return true;
            return now - last >= Math.Max(0.01f, interval);
        }

        public static bool ShouldRefreshDefinition(float now, float last, float interval, bool force)
        {
            if (force || last < 0f || now < last) return true;
            return now - last >= Math.Max(1f, interval);
        }

        public static bool Bind()
        {
            _why = "";
            try
            {
                _characterType = ReflectionUtil.FindType("Gameplay.Units.Characters.Character")
                                 ?? ReflectionUtil.FindType("Gameplay.Units.Character");
                if (_characterType == null) { _why = "no Character type"; return false; }
                _id = _characterType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
                _position = _characterType.GetProperty("Position",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform", BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                    {
                        // transform.position is the writable one; Character.Position may be
                        // a read-only view of it
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                    }
                }
                Type citizens = ReflectionUtil.FindType("Controllers.CharacterLogic.CitizensController");
                if (citizens != null)
                    _citizens = citizens.GetProperty("Citizens",
                        BindingFlags.Public | BindingFlags.Instance);
                Type workers = ReflectionUtil.FindType(
                    "Gameplay.Units.Player.Workers.WorkersController");
                if (workers != null)
                    _workers = workers.GetProperty("Workers",
                        BindingFlags.Public | BindingFlags.Instance);

                _bound = _id != null && _position != null
                         && (_citizens != null || _workers != null);
                if (!_bound) _why = "character spine incomplete";
                return _bound;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        public static void Unbind()
        {
            _bound = false;
            Index.Clear();
            Definitions.Clear(); Pending.Clear();
            LastSentState.Clear(); LastSentAt.Clear();
            Roles.Clear();
            RosterCache.Clear();
            CombatRosterCache.Clear();
            GatherCache.Clear();
            RosterSeen.Clear();
            _enemyGroupsControllerType = null;
            _squadsControllerType = null;
            _groupType = null;
            _enemyGroups = null;
            _squads = null;
            _groupCharacters = null;
            _rosterCacheAt = -999f;
            _rosterCacheReady = false;
            _rosterRefreshes = 0;
            _cursor = 0;
            _driven = _missing = 0;
            _why = "unbound";
        }

        // ------------------------------------------------------------- host side

        /// <summary>
        /// Sample the next slice, sending only changes or wall-clock corrections.
        /// Private join snapshots never advance this room-wide broadcast baseline.
        /// </summary>
        public static List<UnitState> Collect()
        {
            var result = new List<UnitState>();
            if (!_bound) return result;
            List<object> all = CachedRoster(false);
            if (all.Count == 0) return result;
            float now = UnityEngine.Time.unscaledTime;
            int start, take;
            NextWindow(all.Count, _cursor, MaxPerTick, out start, out take);
            _cursor = (start + take) % all.Count;
            for (int i = 0; i < take; i++)
            {
                object character = all[(start + i) % all.Count];
                if (character == null) continue;
                UnitState state = Describe(character);
                if (state == null) continue;
                UnitState previous; float sentAt;
                bool refresh = !LastSentAt.TryGetValue(state.Id, out sentAt)
                    || now - sentAt >= PositionRefreshSeconds || now < sentAt;
                bool changed = !LastSentState.TryGetValue(state.Id, out previous)
                    || NetFixed.FromMeters(state.X) != NetFixed.FromMeters(previous.X)
                    || NetFixed.FromMeters(state.Z) != NetFixed.FromMeters(previous.Z)
                    || state.Owner != previous.Owner || state.Soldier != previous.Soldier
                    || !string.IsNullOrEmpty(state.Info);
                if (!changed && !refresh) continue;
                result.Add(state);
                LastSentState[state.Id] = new UnitState
                { Id = state.Id, X = state.X, Z = state.Z, Owner = state.Owner, Soldier = state.Soldier };
                LastSentAt[state.Id] = now;
                if (!string.IsNullOrEmpty(state.Info)) Definitions[state.Id] = now;
            }
            return result;
        }

        private static void Gather(List<object> all)
        {
            all.Clear();
            RosterSeen.Clear();
            AddFrom(_citizens, "Controllers.CharacterLogic.CitizensController", all, RosterSeen);
            AddFrom(_workers, "Gameplay.Units.Player.Workers.WorkersController", all, RosterSeen);
        }

        private static void AddFrom(PropertyInfo prop, string typeName, List<object> into,
                                    HashSet<object> seen)
        {
            if (prop == null) return;
            try
            {
                object controller = GameBridge.Resolve(typeName);
                if (controller == null) return;
                IEnumerable list = prop.GetValue(controller, null) as IEnumerable;
                if (list == null) return;
                foreach (object item in list)
                    if (item != null && seen.Add(item)) into.Add(item);
            }
            catch (Exception) { }
        }

        public static List<UnitState> CollectFull()
        {
            var result = new List<UnitState>();
            if (!_bound) return result;
            foreach (object character in CachedRoster(true))
            {
                UnitState state = Describe(character, true);
                if (state != null) result.Add(state);
            }
            return result;
        }

        private static UnitState Describe(object character, bool full = false)
        {
            try
            {
                string id = _id.GetValue(character, null) as string;
                if (string.IsNullOrEmpty(id)) return null;
                float x, z;
                if (!ReadPosition(character, out x, out z)) return null;
                string info = "";
                float last;
                float now = UnityEngine.Time.unscaledTime;
                if (full || !Definitions.TryGetValue(id, out last)
                    || ShouldRefreshDefinition(now, last, DefinitionRefreshSeconds, false))
                {
                    object data = GameBridge.Member(character, "CharacterInfo");
                    if (data != null) info = Newtonsoft.Json.JsonConvert.SerializeObject(data);
                }
                return new UnitState { Id = id, X = x, Z = z, Owner = NetPopulation.OwnerOf(character),
                    Info = info, Soldier = Convert.ToBoolean(GameBridge.Member(character, "IsSoldier") ?? false) };
            }
            catch (Exception) { return null; }
        }

        private static bool ReadPosition(object character, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object target = _transform == null ? character : _transform.GetValue(character, null);
                object v = target == null ? null : _position.GetValue(target, null);
                if (v == null) return false;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        // ------------------------------------------------------------ guest side

        /// <summary>
        /// Write the host's positions onto our own copy of the same people. Returns
        /// how many were driven; unknown ids are counted (those are people the host
        /// recruited after we joined - they need to be spawned, P2.1d).
        /// </summary>
        public static int Apply(List<UnitState> units)
        {
            if (!_bound || units == null) return 0;
            if (Index.Count == 0) RebuildIndex();
            int applied = 0;
            for (int i = 0; i < units.Count; i++)
            {
                UnitState state = units[i];
                if (state == null || string.IsNullOrEmpty(state.Id)) continue;
                object character;
                if (!Index.TryGetValue(state.Id, out character) || character == null)
                {
                    UnitState definition;
                    if (!string.IsNullOrEmpty(state.Info)) Pending[state.Id] = state;
                    if (!Pending.TryGetValue(state.Id, out definition)) definition = state;
                    definition.X = state.X; definition.Z = state.Z;
                    character = Spawn == null || string.IsNullOrEmpty(definition.Info) ? null : Spawn(definition);
                    if (character == null) { _missing++; continue; }
                    Index[state.Id] = character;
                    Pending.Remove(state.Id);
                }
                if (!string.IsNullOrEmpty(state.Owner)) NetPopulation.Bind(character, state.Owner);
                bool previousRole;
                if (!Roles.TryGetValue(state.Id, out previousRole))
                {
                    bool currentRole = Convert.ToBoolean(GameBridge.Member(character, "IsSoldier") ?? false);
                    if (currentRole != state.Soldier && !NetPopulation.SyncRole(character, state.Soldier)) continue;
                    Roles[state.Id] = state.Soldier;
                }
                else if (previousRole != state.Soldier)
                {
                    if (!NetPopulation.SyncRole(character, state.Soldier)) continue;
                    Roles[state.Id] = state.Soldier;
                }
                // Soldiers walk through the group driver; their definitions still travel
                // here so the group can reference the same native character identities.
                if (state.Soldier && NetGroups.Bound || WritePosition(character, state.X, state.Z)) applied++;
            }
            _driven = applied;
            return applied;
        }

        public static void ApplyPending()
        {
            if (Pending.Count == 0) return;
            var batch = new List<UnitState>();
            foreach (UnitState state in Pending.Values)
            { batch.Add(state); if (batch.Count >= MaxPerTick) break; }
            Apply(batch);
        }

        private static bool WritePosition(object character, float x, float z)
        {
            try
            {
                object transform = _transform == null ? null : _transform.GetValue(character, null);
                if (transform != null)
                {
                    object current = _position.GetValue(transform, null);
                    UnityEngine.Vector3 now = current == null
                        ? new UnityEngine.Vector3(0f, 0f, 0f) : (UnityEngine.Vector3)current;
                    _position.SetValue(transform, new UnityEngine.Vector3(x, now.y, z), null);
                    return true;
                }
                object v = _position.GetValue(character, null);
                if (v == null) return false;
                UnityEngine.Vector3 self = (UnityEngine.Vector3)v;
                _position.SetValue(character, new UnityEngine.Vector3(x, self.y, z), null);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Re-read the local roster; people are born and die between sessions.</summary>
        public static void RebuildIndex()
        {
            Index.Clear();
            if (!_bound) return;
            List<object> all = CachedRoster(true);
            for (int i = 0; i < all.Count; i++)
            {
                object character = all[i];
                if (character == null) continue;
                try
                {
                    string id = _id.GetValue(character, null) as string;
                    if (string.IsNullOrEmpty(id)) continue;
                    Index[id] = character;
                }
                catch (Exception) { }
            }
        }

        // ---------------------------------------------------------------- shared

        /// <summary>The local roster, for layers that need the same people (combat sync).</summary>
        public static List<object> Roster()
        {
            return _bound ? CachedRoster(false) : new List<object>();
        }

        /// <summary>
        /// Everyone whose health matters in a fight: citizens, workers and the people
        /// inside player/enemy groups. Positions still use Roster(); a wave's people are
        /// driven by their group, but their wounds must reach both screens.
        /// </summary>
        public static List<object> CombatRoster()
        {
            if (!_bound) return new List<object>();
            CachedRoster(false);
            return CombatRosterCache;
        }

        private static List<object> CachedRoster(bool force)
        {
            float now;
            try { now = UnityEngine.Time.unscaledTime; }
            catch (Exception) { now = 0f; }
            if (!_rosterCacheReady || ShouldRefreshRosterCache(now, _rosterCacheAt,
                                                               RosterCacheIntervalSeconds, force))
            {
                Gather(GatherCache);
                RosterCache.Clear();
                RosterCache.AddRange(GatherCache);
                PruneSentState();
                CombatRosterCache.Clear();
                CombatRosterCache.AddRange(RosterCache);
                for (int i = 0; i < CombatRosterCache.Count; i++) RosterSeen.Add(CombatRosterCache[i]);
                AddGroupCharacters("Gameplay.Units.Enemy.GroupsController", "Groups",
                                   CombatRosterCache, RosterSeen);
                AddGroupCharacters("Gameplay.Units.SquadsController", "Squads",
                                   CombatRosterCache, RosterSeen);
                _rosterCacheAt = now;
                _rosterCacheReady = true;
                _rosterRefreshes++;
            }
            return RosterCache;
        }

        private static void PruneSentState()
        {
            if (LastSentState.Count == 0) return;
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (object character in RosterCache)
            {
                try
                {
                    string id = _id.GetValue(character, null) as string;
                    if (!string.IsNullOrEmpty(id)) live.Add(id);
                }
                catch (Exception) { }
            }
            var dead = new List<string>();
            foreach (string id in LastSentState.Keys) if (!live.Contains(id)) dead.Add(id);
            foreach (string id in dead)
            { LastSentState.Remove(id); LastSentAt.Remove(id); Definitions.Remove(id); }
        }

        private static void AddGroupCharacters(string controllerName, string listName,
                                               List<object> into, HashSet<object> seen)
        {
            try
            {
                Type controller;
                PropertyInfo listProp;
                if (controllerName == "Gameplay.Units.Enemy.GroupsController")
                {
                    if (_enemyGroupsControllerType == null)
                    {
                        _enemyGroupsControllerType = ReflectionUtil.FindType(controllerName);
                        _enemyGroups = _enemyGroupsControllerType == null ? null
                            : _enemyGroupsControllerType.GetProperty(listName,
                                BindingFlags.Public | BindingFlags.Instance);
                    }
                    controller = _enemyGroupsControllerType;
                    listProp = _enemyGroups;
                }
                else
                {
                    if (_squadsControllerType == null)
                    {
                        _squadsControllerType = ReflectionUtil.FindType(controllerName);
                        _squads = _squadsControllerType == null ? null
                            : _squadsControllerType.GetProperty(listName,
                                BindingFlags.Public | BindingFlags.Instance);
                    }
                    controller = _squadsControllerType;
                    listProp = _squads;
                }
                if (_groupType == null)
                {
                    _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
                    _groupCharacters = _groupType == null ? null
                        : _groupType.GetProperty("Characters",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                PropertyInfo chars = _groupCharacters;
                if (controller == null || listProp == null || chars == null) return;
                object instance = GameBridge.Resolve(controllerName);
                IEnumerable groups = listProp == null || instance == null
                    ? null : listProp.GetValue(instance, null) as IEnumerable;
                if (groups == null || chars == null) return;
                foreach (object g in groups)
                {
                    if (g == null) continue;
                    IEnumerable people = chars.GetValue(g, null) as IEnumerable;
                    if (people == null) continue;
                    foreach (object person in people)
                        if (person != null && seen.Add(person)) into.Add(person);
                }
            }
            catch (Exception) { }
        }

        /// <summary>Local character by the game's stable id, or null.</summary>
        public static object Find(string id)
        {
            if (!_bound || string.IsNullOrEmpty(id)) return null;
            if (Index.Count == 0) RebuildIndex();
            object character;
            return Index.TryGetValue(id, out character) ? character : null;
        }

        public static Type CharacterType { get { return _characterType; } }

        /// <summary>
        /// Ring window over <paramref name="total"/> items: start at the cursor and take
        /// up to <paramref name="max"/>, wrapping. Pure, so the slicing is asserted
        /// offline instead of trusted.
        /// </summary>
        public static void NextWindow(int total, int cursor, int max,
                                      out int start, out int take)
        {
            start = 0;
            take = 0;
            if (total <= 0 || max <= 0) return;
            if (cursor < 0 || cursor >= total) cursor = 0;
            start = cursor;
            take = Math.Min(total, max);
        }

        public static string Line()
        {
            if (!_bound) return "";
            return "镜像 " + _driven + " 人"
                   + (_missing > 0 ? "（" + _missing + " 人本机没有）" : "");
        }
    }
}
