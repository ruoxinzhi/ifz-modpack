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
        internal uint FastSequence;
        internal ulong FastTimestamp;
        internal uint FastWatermark;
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
        private struct RefreshStamp
        {
            public float SentAt, Interval;
        }
        private static readonly Dictionary<string, RefreshStamp> Definitions = new Dictionary<string, RefreshStamp>();
        private static int _definitionSlot, _positionSlot;
        private static readonly Dictionary<string, UnitState> LastSentState = new Dictionary<string, UnitState>();
        private static readonly Dictionary<string, RefreshStamp> LastSentAt = new Dictionary<string, RefreshStamp>();
        private static readonly Dictionary<string, object> LastSentCharacters = new Dictionary<string, object>();
        private static readonly Dictionary<string, UnitState> Pending = new Dictionary<string, UnitState>();
        // A fast movement can beat its reliable creation packet. Keep at most one
        // second of distinct IDs at the normal 400 x 10 Hz budget, outside spawn retries.
        private const int MaxBeforeDefinition = 400 * NetDelta.SendHz;
        private static readonly Dictionary<string, UnitState> BeforeDefinition = new Dictionary<string, UnitState>();
        private static readonly Dictionary<string, uint> AppliedFastSequences =
            new Dictionary<string, uint>(StringComparer.Ordinal);
        private static readonly HashSet<string> FastMoving = new HashSet<string>(StringComparer.Ordinal);
        private static int _pendingCursor;
        private static readonly Dictionary<string, bool> Roles = new Dictionary<string, bool>();
        private struct BatchedMovement
        {
            internal object Character;
            internal float X, Z;
        }
        private static readonly Dictionary<string, BatchedMovement> Movements =
            new Dictionary<string, BatchedMovement>(StringComparer.Ordinal);
        private static bool _batchingMovement;
        private static readonly Newtonsoft.Json.JsonSerializerSettings SafeCharacterJsonSettings =
            new Newtonsoft.Json.JsonSerializerSettings
            {
                MaxDepth = 64,
                TypeNameHandling = Newtonsoft.Json.TypeNameHandling.None,
                ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore
            };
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
        private sealed class CombatGroupWatch
        {
            public EventInfo CountEvent, SwapEvent;
            public List<object> Members = new List<object>();
            public HashSet<object> MemberSet = new HashSet<object>();
            public readonly List<object> Visible = new List<object>();
            public Action<int> CountHandler;
            public Action SwapHandler;
            public int Order;
            public bool Dirty = true, MergeDirty = true;
            public bool Complete { get { return CountEvent != null && SwapEvent != null; } }
            public void CountChanged(int count) { Changed(); }
            public void Changed() { Dirty = true; _combatRosterDirty = true; }
        }
        private static readonly Dictionary<object, CombatGroupWatch> CombatWatches = new Dictionary<object, CombatGroupWatch>();
        private static readonly List<object> CombatGroups = new List<object>();
        private static readonly List<object> GatheredCombatGroups = new List<object>();
        private static readonly List<object> RetiredCombatGroups = new List<object>();
        private static readonly HashSet<object> CombatGroupSeen = new HashSet<object>();
        // A null owner means the resident prefix already contains this identity.
        private static readonly Dictionary<object, CombatGroupWatch> CombatOwners = new Dictionary<object, CombatGroupWatch>();
        private static List<object> GatheredCombatMembers = new List<object>();
        private static HashSet<object> GatheredCombatMemberSeen = new HashSet<object>();
        private static readonly List<object> CombatSegmentTail = new List<object>();
        private static bool _combatRosterReady, _combatRosterDirty = true;
        private static bool _combatStructureDirty = true;
        private static int _combatResidentCount;
        private static float _combatGroupsAt = -999f;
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
        public static bool LastCollectedNeedsReliable { get; private set; }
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

        // Start a new phase after a state change, then retain the full interval
        // for routine corrections so a mass stop cannot synchronise every timer.
        private static RefreshStamp Correction(float now, float interval, bool stagger, int slots, ref int slot)
        {
            if (stagger)
            {
                interval -= slot * NetDelta.SendInterval;
                slot = (slot + 1) % slots;
            }
            return new RefreshStamp { SentAt = now, Interval = interval };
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
            EndMovementBatch(false);
            ClearCombatGroups();
            Index.Clear();
            Definitions.Clear(); _definitionSlot = _positionSlot = 0; Pending.Clear(); _pendingCursor = 0;
            LastSentState.Clear(); LastSentAt.Clear();
            LastSentCharacters.Clear();
            AppliedFastSequences.Clear(); BeforeDefinition.Clear();
            FastMoving.Clear();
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
            LastCollectedNeedsReliable = false;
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
            LastCollectedNeedsReliable = false;
            if (!_bound) return result;
            List<object> all = CachedRoster(false);
            if (all.Count == 0) return result;
            float now = UnityEngine.Time.unscaledTime;
            int start, take;
            NextWindow(all.Count, _cursor, MaxPerTick, out start, out take);
            _cursor = (start + take) % all.Count;
            // A long frame can collapse many scheduled JSON refreshes into one
            // poll. Leave excess timers due for the ring's next visit. Allow at
            // least twice the steady-state demand even for very large rosters.
            int corrections = Math.Max(24, (int)Math.Ceiling(2d * all.Count / (DefinitionRefreshSeconds * NetDelta.SendHz)));
            for (int i = 0; i < take; i++)
            {
                object character = all[(start + i) % all.Count];
                if (character == null) continue;
                UnitState state = DescribeCore(character, false, corrections > 0);
                if (state == null) continue;
                Index[state.Id] = character;
                UnitState previous; RefreshStamp stamp;
                bool initial = !LastSentAt.TryGetValue(state.Id, out stamp) || now < stamp.SentAt;
                bool refresh = initial || now - stamp.SentAt >= stamp.Interval;
                bool hadPrevious = LastSentState.TryGetValue(state.Id, out previous);
                bool positionChanged = hadPrevious
                    && (Math.Abs(NetFixed.FromMeters(state.X) - NetFixed.FromMeters(previous.X)) > NetDelta.MoveEpsilonCm
                    || Math.Abs(NetFixed.FromMeters(state.Z) - NetFixed.FromMeters(previous.Z)) > NetDelta.MoveEpsilonCm
                    );
                bool roleChanged = !hadPrevious || state.Owner != previous.Owner || state.Soldier != previous.Soldier;
                bool definitionChanged = roleChanged || !string.IsNullOrEmpty(state.Info);
                bool changed = positionChanged || definitionChanged;
                bool stopped = !changed && hadPrevious && FastMoving.Contains(state.Id);
                if (!changed && !refresh && !stopped) continue;
                if (stopped) LastCollectedNeedsReliable = true;
                result.Add(state);
                if (definitionChanged) LastCollectedNeedsReliable = true;
                if (LastCollectedNeedsReliable) FastMoving.Remove(state.Id);
                else if (positionChanged) FastMoving.Add(state.Id);
                LastSentState[state.Id] = new UnitState
                { Id = state.Id, X = state.X, Z = state.Z, Owner = state.Owner, Soldier = state.Soldier };
                LastSentAt[state.Id] = Correction(now, PositionRefreshSeconds, initial || positionChanged || stopped || roleChanged,
                    5 * NetDelta.SendHz / 2, ref _positionSlot);
                LastSentCharacters[state.Id] = character;
                if (!string.IsNullOrEmpty(state.Info))
                {
                    bool first = !Definitions.TryGetValue(state.Id, out stamp) || now < stamp.SentAt;
                    if (!first) corrections--;
                    Definitions[state.Id] = Correction(now, DefinitionRefreshSeconds, first, 5 * NetDelta.SendHz, ref _definitionSlot);
                }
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
                    if (GameBridge.Alive(item) && seen.Add(item)) into.Add(item);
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

        public static List<object> CollectGroupMembers(IList<GroupState> groups)
        {
            var members = new List<object>();
            if (groups == null || groups.Count == 0) return members;
            var seen = new HashSet<object>();
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState state = groups[i];
                object group = state == null ? null : NetHost.GroupByHandle(state.Handle);
                IEnumerable people = GameBridge.Member(group, "Characters") as IEnumerable;
                if (people == null) continue;
                foreach (object person in people)
                    if (GameBridge.Alive(person) && seen.Add(person)) members.Add(person);
            }
            return members;
        }

        public static List<UnitState> CollectFull(IList<object> characters)
        {
            var result = new List<UnitState>();
            if (!_bound || characters == null) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < characters.Count; i++)
            {
                // NPCs are built by GroupBuilder, never by the resident mirror factory.
                if (!GameBridge.IsPlayer(characters[i])) continue;
                UnitState state = Describe(characters[i], true);
                if (state != null && seen.Add(state.Id)) result.Add(state);
            }
            return result;
        }

        public static UnitState CollectFullById(string id)
        {
            if (!_bound || string.IsNullOrEmpty(id)) return null;
            object character;
            if (!Index.TryGetValue(id, out character) || !GameBridge.Alive(character))
            {
                character = null;
                List<object> all = CachedRoster(false);
                for (int i = 0; i < all.Count; i++)
                {
                    object candidate = all[i];
                    if (!GameBridge.Alive(candidate)) continue;
                    try
                    {
                        if (!string.Equals(_id.GetValue(candidate, null) as string, id,
                                           StringComparison.Ordinal)) continue;
                        character = candidate;
                        Index[id] = candidate;
                        break;
                    }
                    catch (Exception) { }
                }
                if (character == null) character = NetGroups.FindCharacter(id);
            }
            return GameBridge.Alive(character) ? Describe(character, true) : null;
        }

        public static IEnumerable<NetMessage> BaselineStream()
        {
            if (!_bound) yield break;
            object[][] sources = { CaptureRosterSource(_citizens, "Controllers.CharacterLogic.CitizensController"),
                CaptureRosterSource(_workers, "Gameplay.Units.Player.Workers.WorkersController") };
            var seen = new HashSet<object>(); var batch = new List<UnitState>(); int visited = 0;
            foreach (object[] source in sources)
            foreach (object character in source)
            {
                if (GameBridge.Alive(character) && seen.Add(character))
                { UnitState state = Describe(character, true); if (state != null) batch.Add(state); }
                if (batch.Count == 32) { yield return NetCmd.EncUnits(batch); batch.Clear(); }
                if (++visited == 32) { visited = 0; yield return null; }
            }
            if (batch.Count > 0) yield return NetCmd.EncUnits(batch);
        }

        private static object[] CaptureRosterSource(PropertyInfo property, string controllerName)
        {
            if (property == null) return new object[0];
            try
            {
                object controller = GameBridge.Resolve(controllerName);
                IEnumerable source = controller == null ? null : property.GetValue(controller, null) as IEnumerable;
                if (source == null) return new object[0];
                // Native rosters are List<Character>; copy references before yielding so
                // recruitment or role changes cannot invalidate a suspended enumerator.
                ICollection collection = source as ICollection;
                if (collection != null)
                { var captured = new object[collection.Count]; collection.CopyTo(captured, 0); return captured; }
                var items = new List<object>();
                foreach (object item in source) items.Add(item);
                return items.ToArray();
            }
            catch (Exception) { return new object[0]; }
        }

        private static UnitState Describe(object character, bool full)
        { return DescribeCore(character, full, true); }

        private static UnitState DescribeCore(object character, bool full, bool allowCorrection)
        {
            if (!GameBridge.Alive(character)) return null;
            try
            {
                string id = _id.GetValue(character, null) as string;
                if (string.IsNullOrEmpty(id)) return null;
                float x, z;
                if (!ReadPosition(character, out x, out z)) return null;
                string info = "";
                RefreshStamp last;
                float now = UnityEngine.Time.unscaledTime;
                if (full || !Definitions.TryGetValue(id, out last) || now < last.SentAt
                    || allowCorrection && ShouldRefreshDefinition(now, last.SentAt, last.Interval, false))
                {
                    object data = GameBridge.Member(character, "CharacterInfo");
                    if (data != null) info = Newtonsoft.Json.JsonConvert.SerializeObject(data, SafeCharacterJsonSettings);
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

        // Defer only replaceable position writes in a main-thread receive burst.
        // Definitions, bindings, role changes, deaths and sequence checks stay ordered.
        internal static void BeginMovementBatch()
        {
            _batchingMovement = true;
        }

        internal static void EndMovementBatch(bool apply)
        {
            if (!_batchingMovement) return;
            _batchingMovement = false;
            if (Movements.Count == 0) return;
            try
            {
                if (!apply || !_bound) return;
                foreach (var item in Movements)
                {
                    object character;
                    if (!Index.TryGetValue(item.Key, out character)
                        || !ReferenceEquals(character, item.Value.Character) || !GameBridge.Alive(character)
                        || NetCombat.ResidentDeathReceived(item.Key)) continue;
                    WritePosition(character, item.Value.X, item.Value.Z);
                }
            }
            finally { Movements.Clear(); }
        }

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
                if (NetCombat.ResidentDeathReceived(state.Id))
                {
                    if (_batchingMovement) Movements.Remove(state.Id);
                    Pending.Remove(state.Id);
                    BeforeDefinition.Remove(state.Id);
                    if (Index.TryGetValue(state.Id, out character)) NetCombat.ApplyResidentDeath(state.Id, character);
                    Index.Remove(state.Id); Roles.Remove(state.Id);
                    RecordFastApplied(state);
                    continue;
                }
                uint previous;
                if (AppliedFastSequences.TryGetValue(state.Id, out previous) && IsStale(state, previous)) continue;
                // The role travels with the position. An old definition may fill in
                // missing identity data but must never undo a newer conversion.
                UnitState waiting;
                if ((Pending.TryGetValue(state.Id, out waiting) || BeforeDefinition.TryGetValue(state.Id, out waiting))
                    && !ReferenceEquals(waiting, state))
                {
                    if (IsStale(state, SequenceOf(waiting)))
                    {
                        if (string.IsNullOrEmpty(state.Info) || !string.IsNullOrEmpty(waiting.Info)) continue;
                        waiting.Info = state.Info;
                        if (string.IsNullOrEmpty(waiting.Owner)) waiting.Owner = state.Owner;
                        state = waiting;
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(state.Info)) state.Info = waiting.Info;
                        if (string.IsNullOrEmpty(state.Owner)) state.Owner = waiting.Owner;
                    }
                }
                if (_batchingMovement) Movements.Remove(state.Id);
                if (!Index.TryGetValue(state.Id, out character) || !GameBridge.Alive(character))
                {
                    Index.Remove(state.Id);
                    Roles.Remove(state.Id);
                    if (string.IsNullOrEmpty(state.Info))
                    {
                        if (state.FastSequence != 0U && (BeforeDefinition.Count < MaxBeforeDefinition
                            || BeforeDefinition.ContainsKey(state.Id))) BeforeDefinition[state.Id] = state;
                        _missing++; continue;
                    }
                    BeforeDefinition.Remove(state.Id);
                    Pending[state.Id] = state;
                    character = Spawn == null ? null : Spawn(state);
                    if (!GameBridge.Alive(character)) { _missing++; continue; }
                    Index[state.Id] = character;
                }
                BeforeDefinition.Remove(state.Id);
                if (!string.IsNullOrEmpty(state.Owner)) NetPopulation.Bind(character, state.Owner);
                bool previousRole;
                if (!Roles.TryGetValue(state.Id, out previousRole))
                    previousRole = Convert.ToBoolean(GameBridge.Member(character, "IsSoldier") ?? false);
                if (previousRole != state.Soldier && !NetPopulation.SyncRole(character, state.Soldier))
                {
                    Pending[state.Id] = state;
                    continue;
                }
                Pending.Remove(state.Id);
                Roles[state.Id] = state.Soldier;
                // Soldiers walk through the group driver; their definitions still travel
                // here so the group can reference the same native character identities.
                if (state.Soldier && NetGroups.Bound) applied++;
                else if (_batchingMovement && state.FastSequence != 0U && !state.Soldier
                    && !previousRole && string.IsNullOrEmpty(state.Info))
                {
                    Movements[state.Id] = new BatchedMovement { Character = character, X = state.X, Z = state.Z };
                    applied++;
                }
                else if (WritePosition(character, state.X, state.Z)) applied++;
                RecordFastApplied(state);
            }
            _driven = applied;
            return applied;
        }

        private static uint SequenceOf(UnitState state)
        {
            return state.FastSequence == 0U ? state.FastWatermark : state.FastSequence;
        }

        private static bool IsStale(UnitState state, uint previous)
        {
            // Equal watermarks are valid ordered corrections; equal fast IDs are duplicates.
            return state.FastSequence == 0U ? IsNewerFastSequence(previous, state.FastWatermark)
                : !IsNewerFastSequence(state.FastSequence, previous);
        }

        private static void RecordFastApplied(UnitState state)
        {
            if (state == null || string.IsNullOrEmpty(state.Id)) return;
            uint next = SequenceOf(state);
            uint previous;
            if (AppliedFastSequences.TryGetValue(state.Id, out previous)
                && IsNewerFastSequence(previous, next)) return;
            AppliedFastSequences[state.Id] = next;
        }

        private static bool IsNewerFastSequence(uint candidate, uint previous)
        {
            return candidate != previous && unchecked((int)(candidate - previous)) > 0;
        }

        public static void ApplyPending()
        {
            if (Pending.Count == 0) return;
            Apply(NetSync.PendingBatch(Pending, MaxPerTick, ref _pendingCursor));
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
                if (!GameBridge.Alive(character)) continue;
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
            float now;
            try { now = UnityEngine.Time.unscaledTime; }
            catch (Exception) { now = 0f; }
            if (!_combatRosterReady || ShouldRefreshRosterCache(now, _combatGroupsAt, RosterCacheIntervalSeconds, false))
                RefreshCombatGroups(now);
            if (!_combatRosterReady || _combatRosterDirty)
            {
                foreach (object group in CombatGroups)
                {
                    if (!GameBridge.Alive(group)) { _combatStructureDirty = true; continue; }
                    CombatGroupWatch watch = CombatWatches[group];
                    if (watch.Dirty) RefreshCombatMembers(group, watch);
                }
                if (_combatStructureDirty) RebuildCombatRoster();
                else UpdateCombatSegments();
                _combatRosterDirty = false;
                _combatRosterReady = true;
            }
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
                if (!SameRoster(RosterCache, GatherCache)) _combatRosterDirty = _combatStructureDirty = true;
                RosterCache.Clear();
                RosterCache.AddRange(GatherCache);
                PruneSentState();
                _rosterCacheAt = now;
                _rosterCacheReady = true;
                _rosterRefreshes++;
            }
            return RosterCache;
        }

        private static bool SameRoster(List<object> first, List<object> second)
        {
            if (first.Count != second.Count) return false;
            for (int i = 0; i < first.Count; i++) if (!ReferenceEquals(first[i], second[i])) return false;
            return true;
        }

        private static void RefreshCombatMembers(object group, CombatGroupWatch watch)
        {
            GatheredCombatMembers.Clear();
            GatheredCombatMemberSeen.Clear();
            watch.Dirty = false;
            try
            {
                IEnumerable people = _groupCharacters == null ? null : _groupCharacters.GetValue(group, null) as IEnumerable;
                if (people != null)
                    foreach (object person in people)
                        if (GameBridge.Alive(person) && GatheredCombatMemberSeen.Add(person)) GatheredCombatMembers.Add(person);
            }
            catch (Exception) { }
            List<object> previous = watch.Members;
            HashSet<object> previousSet = watch.MemberSet;
            watch.Members = GatheredCombatMembers;
            watch.MemberSet = GatheredCombatMemberSeen;
            GatheredCombatMembers = previous;
            GatheredCombatMemberSeen = previousSet;
            watch.MergeDirty = true;
            if (_combatStructureDirty) return;

            foreach (object person in previous)
            {
                if (watch.MemberSet.Contains(person)) continue;
                CombatGroupWatch owner;
                if (!CombatOwners.TryGetValue(person, out owner) || !ReferenceEquals(owner, watch)) continue;
                CombatOwners.Remove(person);
                // A member can also be a resident or be in both groups during a transfer.
                foreach (object otherGroup in CombatGroups)
                {
                    CombatGroupWatch other = CombatWatches[otherGroup];
                    if (!GameBridge.Alive(otherGroup) || !other.MemberSet.Contains(person)) continue;
                    CombatOwners[person] = other;
                    other.MergeDirty = true;
                    break;
                }
            }
            foreach (object person in watch.Members)
            {
                if (previousSet.Contains(person)) continue;
                CombatGroupWatch owner;
                if (!CombatOwners.TryGetValue(person, out owner)) CombatOwners[person] = watch;
                else if (owner != null && owner.Order > watch.Order)
                {
                    owner.MergeDirty = true;
                    CombatOwners[person] = watch;
                }
            }
        }

        private static void RebuildCombatRoster()
        {
            CombatOwners.Clear();
            CombatRosterCache.Clear();
            foreach (object person in RosterCache)
                if (GameBridge.Alive(person) && !CombatOwners.ContainsKey(person))
                { CombatOwners.Add(person, null); CombatRosterCache.Add(person); }
            _combatResidentCount = CombatRosterCache.Count;
            foreach (object group in CombatGroups)
            {
                CombatGroupWatch watch = CombatWatches[group];
                watch.Visible.Clear();
                watch.MergeDirty = false;
                if (!GameBridge.Alive(group)) continue;
                foreach (object person in watch.Members)
                    if (!CombatOwners.ContainsKey(person))
                    { CombatOwners.Add(person, watch); watch.Visible.Add(person); CombatRosterCache.Add(person); }
            }
            _combatStructureDirty = false;
        }

        private static void UpdateCombatSegments()
        {
            // Preserve source order while rewriting only changed group segments.
            int start = _combatResidentCount;
            foreach (object group in CombatGroups)
            {
                CombatGroupWatch watch = CombatWatches[group];
                if (watch.MergeDirty)
                {
                    int previousCount = watch.Visible.Count;
                    watch.Visible.Clear();
                    foreach (object person in watch.Members)
                    {
                        CombatGroupWatch owner;
                        if (CombatOwners.TryGetValue(person, out owner) && ReferenceEquals(owner, watch)) watch.Visible.Add(person);
                    }
                    int common = Math.Min(previousCount, watch.Visible.Count);
                    for (int i = 0; i < common; i++) CombatRosterCache[start + i] = watch.Visible[i];
                    if (previousCount > common) CombatRosterCache.RemoveRange(start + common, previousCount - common);
                    else if (watch.Visible.Count > common)
                    {
                        CombatSegmentTail.Clear();
                        for (int i = common; i < watch.Visible.Count; i++) CombatSegmentTail.Add(watch.Visible[i]);
                        CombatRosterCache.InsertRange(start + common, CombatSegmentTail);
                    }
                    watch.MergeDirty = false;
                }
                start += watch.Visible.Count;
            }
        }

        private static void RefreshCombatGroups(float now)
        {
            GatheredCombatGroups.Clear();
            CombatGroupSeen.Clear();
            AddCombatGroups("Gameplay.Units.Enemy.GroupsController", "Groups", GatheredCombatGroups, CombatGroupSeen);
            AddCombatGroups("Gameplay.Units.SquadsController", "Squads", GatheredCombatGroups, CombatGroupSeen);
            if (!SameRoster(CombatGroups, GatheredCombatGroups)) _combatRosterDirty = _combatStructureDirty = true;
            int order = 0;
            foreach (object group in GatheredCombatGroups)
            {
                CombatGroupWatch watch;
                if (!CombatWatches.TryGetValue(group, out watch))
                {
                    watch = WatchCombatGroup(group);
                    CombatWatches.Add(group, watch);
                }
                watch.Order = order++;
                // Incomplete native bindings retain the existing bounded membership poll.
                if (!watch.Complete) watch.Changed();
            }
            RetiredCombatGroups.Clear();
            foreach (object group in CombatWatches.Keys)
                if (!CombatGroupSeen.Contains(group)) RetiredCombatGroups.Add(group);
            foreach (object group in RetiredCombatGroups)
            {
                UnwatchCombatGroup(group, CombatWatches[group]);
                CombatWatches.Remove(group);
            }
            CombatGroups.Clear();
            CombatGroups.AddRange(GatheredCombatGroups);
            _combatGroupsAt = now;
        }

        private static CombatGroupWatch WatchCombatGroup(object group)
        {
            var watch = new CombatGroupWatch();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            try
            {
                EventInfo count = group.GetType().GetEvent("CharactersNumberChanged", flags);
                EventInfo swap = group.GetType().GetEvent("OnCharactersSwaped", flags);
                if (count == null || count.EventHandlerType != typeof(Action<int>)
                    || swap == null || swap.EventHandlerType != typeof(Action)) return watch;
                watch.CountHandler = watch.CountChanged;
                watch.SwapHandler = watch.Changed;
                count.AddEventHandler(group, watch.CountHandler);
                watch.CountEvent = count;
                swap.AddEventHandler(group, watch.SwapHandler);
                watch.SwapEvent = swap;
            }
            catch (Exception) { UnwatchCombatGroup(group, watch); }
            return watch;
        }

        private static void UnwatchCombatGroup(object group, CombatGroupWatch watch)
        {
            try { if (watch.CountEvent != null) watch.CountEvent.RemoveEventHandler(group, watch.CountHandler); }
            catch (Exception) { }
            try { if (watch.SwapEvent != null) watch.SwapEvent.RemoveEventHandler(group, watch.SwapHandler); }
            catch (Exception) { }
            watch.CountEvent = watch.SwapEvent = null;
            watch.CountHandler = null;
            watch.SwapHandler = null;
            watch.Members.Clear();
            watch.MemberSet.Clear();
            watch.Visible.Clear();
        }

        private static void ClearCombatGroups()
        {
            foreach (KeyValuePair<object, CombatGroupWatch> entry in CombatWatches) UnwatchCombatGroup(entry.Key, entry.Value);
            CombatWatches.Clear();
            CombatGroups.Clear();
            GatheredCombatGroups.Clear();
            RetiredCombatGroups.Clear();
            CombatGroupSeen.Clear();
            CombatOwners.Clear();
            GatheredCombatMembers.Clear();
            GatheredCombatMemberSeen.Clear();
            CombatSegmentTail.Clear();
            _combatRosterReady = false;
            _combatRosterDirty = true;
            _combatStructureDirty = true;
            _combatResidentCount = 0;
            _combatGroupsAt = -999f;
        }

        private static void PruneSentState()
        {
            if (LastSentState.Count == 0) return;
            var dead = new List<string>();
            foreach (KeyValuePair<string, object> sent in LastSentCharacters)
                if (!RosterSeen.Contains(sent.Value)) dead.Add(sent.Key);
            foreach (string id in dead)
            { LastSentState.Remove(id); LastSentAt.Remove(id); LastSentCharacters.Remove(id); Definitions.Remove(id); }
        }

        private static void AddCombatGroups(string controllerName, string listName,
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
                    if (GameBridge.Alive(g) && seen.Add(g)) into.Add(g);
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
            if (Index.TryGetValue(id, out character))
            {
                if (GameBridge.Alive(character)) return character;
                Index.Remove(id); Roles.Remove(id);
            }
            return NetGroups.FindCharacter(id);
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
