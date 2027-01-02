using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>One group as the host has it.</summary>
    public sealed class GroupState
    {
        public string Id;         // Group.Id - stable across a shared save
        public string Draft;      // Group.Type => Draft.name
        public float X, Z;
        public int Members;
        public int Handle;        // the host's order handle: lets the guest act at once
        public string Owner;      // seat that owns this squad (null = unclaimed / horde)
        public string Name;       // null when a legacy sender supplied no custom name
        public string[] CharacterIds = new string[0];
        internal long MembershipRevision;
        internal bool MembershipEventsTracked;
        internal uint FastSequence;
        internal ulong FastTimestamp;
        internal uint FastWatermark;
    }

    /// <summary>
    /// Drives the guest's groups from the host's groups.
    ///
    /// Why groups and not individuals: in this game a squad walks as a squad
    /// (Group.MoveTo, Group.cs:2887). Handing the group the host's destination makes
    /// the guest's own characters really walk there - native path, native animation,
    /// no teleporting statues - which is exactly the "rendering like single player"
    /// requirement. Individuals may take slightly different steps; that is the
    /// tolerance the requirement allows.
    ///
    /// Verified surfaces:
    ///   Group.Id (Group.cs:478), Group.Type/Draft (:490/498), Group.Characters (:472)
    ///   GroupsController.Groups (:58)  - enemies and the player's own squads
    ///   GroupBuilder.Clear().SetCharactersCountToCreate(n).SetPosition(p).Build(draft)
    ///   GroupsConfig.GetDraftByName (GroupsConfig.cs:24)
    /// </summary>
    public static class NetGroups
    {
        /// <summary>A new destination must differ by this much before we re-order.</summary>
        public static float RepathDistance = 4f;

        /// <summary>
        /// Continuous movement tolerates the pathfinding dead-band above.
        /// Once the host destination stops changing, the guest closes the
        /// remaining gap so a stop is never permanently a few metres off.
        /// </summary>
        public static float SettleDelaySeconds = 0.25f;
        public const int SettleEpsilonCm = 5;

        /// <summary>Deaths applied per tick, so a wiped squad does not stall a frame.</summary>
        public static int TrimPerTick = 8;

        /// <summary>Groups per message (squads are few; this is a safety cap).</summary>
        public static int MaxPerMessage = 64;

        /// <summary>
        /// Position change below this (cm) counts as "still in the same place", the
        /// same tolerance the delta channel uses. A squad standing guard no longer
        /// puts a full packet on the wire four times a second.
        /// </summary>
        public const int MoveEpsilonCm = 20;

        /// <summary>
        /// Even when nothing changed, re-send the whole roster this often. This heals
        /// any state drift on a long-running guest without paying for every poll.
        /// Time-based, not a poll counter: the poll rate can change freely without
        /// silently turning this into a full packet several times a second.
        /// </summary>
        public const float FullResyncSeconds = 5f;

        /// <summary>Last state actually put on the wire, by group id.</summary>
        private static readonly Dictionary<string, GroupState> LastSentState =
            new Dictionary<string, GroupState>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> LastSentAt =
            new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, GroupState> KnownGroups =
            new Dictionary<string, GroupState>(StringComparer.Ordinal);
        private sealed class MembershipListener
        {
            private readonly object _group;
            public MembershipListener(object group) { _group = group; }
            public void CountChanged(int count) { InvalidateMembership(_group); }
            public void Swapped() { InvalidateMembership(_group); }
        }
        private sealed class MembershipWatch
        {
            public EventInfo CountEvent, SwapEvent;
            public Delegate CountHandler, SwapHandler;
            public MembershipListener Listener;
            public bool Dirty = true, Ready, EventsTracked;
            public int Count;
            public long Revision, SeenGeneration, ChangeVersion;
            public string Id;
            public string[] CharacterIds = new string[0];
        }
        private static readonly Dictionary<object, MembershipWatch> MembershipWatches =
            new Dictionary<object, MembershipWatch>(NetEconomy.ReferenceComparer.Instance);
        private struct HostMember
        {
            public MembershipWatch Watch;
            public object Person;
        }
        // Enemy groups are not part of the citizens/workers index.
        private static readonly Dictionary<string, HostMember> HostMembers =
            new Dictionary<string, HostMember>(StringComparer.Ordinal);

        internal static object HostCharacter(string id)
        {
            HostMember member;
            return !string.IsNullOrEmpty(id) && HostMembers.TryGetValue(id, out member)
                && GameBridge.Alive(member.Person) ? member.Person : null;
        }

        internal static string[] HostRoster(string id)
        {
            object group;
            MembershipWatch watch;
            return GroupsById.TryGetValue(id, out group) && MembershipWatches.TryGetValue(group, out watch)
                ? watch.CharacterIds : null;
        }

        private static void UnindexMembers(MembershipWatch watch)
        {
            foreach (string id in watch.CharacterIds)
                if (HostMembers.TryGetValue(id, out HostMember member) && ReferenceEquals(member.Watch, watch))
                    HostMembers.Remove(id);
        }
        private static readonly Dictionary<string, object> GroupsById =
            new Dictionary<string, object>(StringComparer.Ordinal);
        private static readonly List<object> RetiredMembershipGroups = new List<object>();
        private static long _membershipGeneration;
        private static int _cursor;
        /// <summary>How many groups the last Collect() put on the wire.</summary>
        public static int LastSent;
        public static bool LastCollectedNeedsReliable { get; private set; }

        private static Type _groupType;
        private static Type _draftType;
        private static Type _configType;
        private static PropertyInfo _id;
        private static PropertyInfo _type;
        private static PropertyInfo _characters;
        private static PropertyInfo _groups;
        private static MethodInfo _moveTo;
        private static MethodInfo _getDraftByName;
        private static MethodInfo _build;
        private static MethodInfo _removeCharacter;   // Group.RemoveCharacter
        private static MethodInfo _killAll;           // Group.KillAllCharacters
        private static MethodInfo _characterKill;     // Character.Kill
        private static MethodInfo _swapMembers;       // Group.SwapTwoMembers
        private static MethodInfo _retireEmpty;       // Group.SetGroupAsEmpty
        private static readonly Dictionary<int, object> ByHandleMap =
            new Dictionary<int, object>();
        private static readonly Dictionary<int, string> HandleIds = new Dictionary<int, string>();
        private static int _trimmed;
        private static int _wiped;
        private static PropertyInfo _transform;
        private static PropertyInfo _position;
        private static object _groupsConfig;

        private static bool _bound;
        private static string _why = "not bound";

        private static readonly Dictionary<string, object> Index = new Dictionary<string, object>();
        private static readonly Dictionary<string, GroupState> PendingGroups = new Dictionary<string, GroupState>();
        private static int _pendingCursor;
        private static readonly Dictionary<string, float[]> LastTarget = new Dictionary<string, float[]>();
        private static readonly Dictionary<string, Dictionary<string, object>> GroupCharacters =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, object> CharacterAliases =
            new Dictionary<string, object>(StringComparer.Ordinal);
        private sealed class FollowTarget
        {
            public float X, Z, StableSince;
            public bool HasPosition;
            public LocalMove Prediction;
            public readonly List<LocalMove> Queued = new List<LocalMove>();
        }
        internal sealed class LocalMove
        {
            internal string Id, Owner;
            internal int Handle;
            internal object Group, Order;
            internal bool Waiting, Accepted;
            internal float Started, Until;
        }
        private static readonly Dictionary<string, FollowTarget> FollowTargets =
            new Dictionary<string, FollowTarget>(StringComparer.Ordinal);
        private static readonly HashSet<string> Unsettled = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> SettleWindow = new List<string>();
        private static float _nextSettleAt = float.PositiveInfinity;
        private struct BatchedMovement
        {
            internal object Group;
            internal GroupState State;
        }
        private static readonly Dictionary<string, BatchedMovement> Movements =
            new Dictionary<string, BatchedMovement>(StringComparer.Ordinal);
        private static bool _batchingMovement;
        private static readonly Dictionary<string, uint> AppliedFastSequences =
            new Dictionary<string, uint>(StringComparer.Ordinal);
        private static readonly HashSet<string> FastMovingGroups =
            new HashSet<string>(StringComparer.Ordinal);
        private static int _driven;
        private static int _spawned;
        private static int _ordered;

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }
        public static int Driven { get { return _driven; } }
        public static int Spawned { get { return _spawned; } }
        public static int Ordered { get { return _ordered; } }

        public static bool Bind()
        {
            _why = "";
            try
            {
                _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
                if (_groupType == null) { _why = "no Group type"; return false; }
                _id = _groupType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
                _type = _groupType.GetProperty("Type", BindingFlags.Public | BindingFlags.Instance);
                _characters = _groupType.GetProperty("Characters",
                    BindingFlags.Public | BindingFlags.Instance);
                _moveTo = _groupType.GetMethod("MoveTo", BindingFlags.Public | BindingFlags.Instance);

                Type controller = ReflectionUtil.FindType("Gameplay.Units.Enemy.GroupsController");
                if (controller != null)
                    _groups = controller.GetProperty("Groups", BindingFlags.Public | BindingFlags.Instance);

                Type config = ReflectionUtil.FindType("Gameplay.Units.Enemy.GroupsConfig");
                if (config != null)
                {
                    _configType = config;
                    _getDraftByName = config.GetMethod("GetDraftByName",
                        BindingFlags.Public | BindingFlags.Instance);
                    _groupsConfig = ResolveConfig(config, "GroupsConfig");
                }
                _draftType = ReflectionUtil.FindType("Gameplay.Units.GroupDraft");

                Type builder = ReflectionUtil.FindType("Gameplay.Units.GroupBuilder");
                if (builder != null)
                {
                    foreach (MethodInfo m in builder.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        if (m.Name == "Build" && m.GetParameters().Length == 1)
                        {
                            _build = m;
                            break;
                        }
                }

                if (_groupType != null)
                {
                    _removeCharacter = _groupType.GetMethod("RemoveCharacter",
                        BindingFlags.Public | BindingFlags.Instance);
                    _killAll = _groupType.GetMethod("KillAllCharacters",
                        BindingFlags.Public | BindingFlags.Instance);
                    _swapMembers = _groupType.GetMethod("SwapTwoMembers",
                        BindingFlags.Public | BindingFlags.Instance);
                    _retireEmpty = _groupType.GetMethod("SetGroupAsEmpty",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                Type characterType = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
                if (characterType != null)
                    _characterKill = characterType.GetMethod("Kill",
                        BindingFlags.Public | BindingFlags.Instance);

                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform", BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }

                _bound = _id != null && _type != null && _characters != null && _moveTo != null
                         && _groups != null && _transform != null && _position != null;
                if (!_bound) _why = "group spine incomplete";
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
            ClearMembershipWatches();
            PendingGroups.Clear(); _pendingCursor = 0;
            Index.Clear();
            LastTarget.Clear();
            ByHandleMap.Clear();
            HandleIds.Clear();
            GroupCharacters.Clear(); CharacterAliases.Clear(); KnownGroups.Clear();
            ClearFollowTargets();
            AppliedFastSequences.Clear();
            FastMovingGroups.Clear();
            // Match NetCombat.Unbind(): a room that ends must not leave the next room
            // a change baseline built from the previous run's squads.
            LastSentState.Clear();
            LastSentAt.Clear();
            _cursor = 0;
            LastSent = 0;
            LastCollectedNeedsReliable = false;
            _driven = _spawned = _ordered = _trimmed = _wiped = 0;
            _why = "unbound";
        }

        public static void Reset()
        {
            EndMovementBatch(false);
            ClearMembershipWatches();
            PendingGroups.Clear(); _pendingCursor = 0;
            Index.Clear();
            LastTarget.Clear();
            ByHandleMap.Clear();
            HandleIds.Clear();
            GroupCharacters.Clear(); CharacterAliases.Clear(); KnownGroups.Clear();
            ClearFollowTargets();
            AppliedFastSequences.Clear();
            FastMovingGroups.Clear();
            LastSentState.Clear();
            LastSentAt.Clear();
            _cursor = 0;
            LastSent = 0;
            LastCollectedNeedsReliable = false;
            _driven = _spawned = _ordered = _trimmed = _wiped = 0;
        }

        // ------------------------------------------------------------- host side

        /// <summary>
        /// The mirror view: every group this machine has a handle for, with the owner the
        /// host reported. Used by the guest for the same questions the host answers with
        /// Collect() - who is near a base, who can be attacked.
        /// </summary>
        public static List<GroupState> Mirror()
        {
            var list = new List<GroupState>();
            foreach (KeyValuePair<int, object> kv in ByHandleMap)
            {
                if (kv.Value == null) continue;
                float x, z;
                if (!ReadPosition(kv.Value, out x, out z)) continue;
                list.Add(new GroupState
                {
                    Handle = kv.Key,
                    X = x,
                    Z = z,
                    Owner = NetCoop.OwnerOfSquad(kv.Key)
                });
            }
            return list;
        }

        /// <summary>
        /// Pure change test for one squad. A group goes on the wire only when something
        /// a guest can see changed: destination, size, owner, blueprint or handle.
        /// Position is compared at centimetre resolution so a jittering idle squad
        /// does not keep the channel busy.
        /// </summary>
        public static bool ShouldSend(GroupState now, GroupState prev)
        {
            return ShouldSend(now, prev, false);
        }

        /// <summary>
        /// forceFull is for one targeted session (a guest just took its seat). The change
        /// cache is global, not per session: a squad already shown to an older guest looks
        /// "unchanged" to the newcomer, so the newcomer needs every squad unconditionally.
        /// </summary>
        public static bool ShouldSend(GroupState now, GroupState prev, bool forceFull)
        {
            if (now == null) return false;
            if (forceFull || prev == null) return true;
            if (now.Members != prev.Members || now.Handle != prev.Handle) return true;
            if (!string.Equals(now.Id, prev.Id, StringComparison.Ordinal)) return true;
            if (!string.Equals(now.Owner, prev.Owner, StringComparison.Ordinal)) return true;
            if (!string.Equals(now.Draft, prev.Draft, StringComparison.Ordinal)) return true;
            if (!string.Equals(now.Name, prev.Name, StringComparison.Ordinal)) return true;
            if (now.MembershipEventsTracked && prev.MembershipEventsTracked)
                return now.MembershipRevision != prev.MembershipRevision
                    || Math.Abs(NetFixed.FromMeters(now.X) - NetFixed.FromMeters(prev.X)) > MoveEpsilonCm
                    || Math.Abs(NetFixed.FromMeters(now.Z) - NetFixed.FromMeters(prev.Z)) > MoveEpsilonCm;
            string[] a = now.CharacterIds ?? new string[0], b = prev.CharacterIds ?? new string[0];
            if (a.Length != b.Length) return true;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return true;
            return Math.Abs(NetFixed.FromMeters(now.X) - NetFixed.FromMeters(prev.X)) > MoveEpsilonCm
                || Math.Abs(NetFixed.FromMeters(now.Z) - NetFixed.FromMeters(prev.Z)) > MoveEpsilonCm;
        }

        public static List<GroupState> Collect()
        {
            return Collect(false);
        }

        public static List<GroupState> CollectSelected(HashSet<string> ids)
        {
            var result = new List<GroupState>();
            if (!_bound || ids == null || ids.Count == 0) return result;
            var missing = new HashSet<string>(ids, StringComparer.Ordinal);
            var selected = new HashSet<object>(GroupReferences.Instance);
            foreach (string id in ids)
            {
                object group;
                if (!GroupsById.TryGetValue(id, out group) || !GameBridge.Alive(group)) continue;
                if (selected.Add(group))
                {
                    GroupState state = Describe(group, true);
                    if (state != null && state.Id == id) { result.Add(state); missing.Remove(id); }
                }
            }
            if (missing.Count == 0) return result;
            foreach (object group in Gather())
            {
                string id;
                try { id = _id.GetValue(group, null) as string; }
                catch (Exception) { continue; }
                if (string.IsNullOrEmpty(id) || !missing.Contains(id) || !selected.Add(group)) continue;
                GroupState state = Describe(group, true);
                if (state == null || state.Id != id) continue;
                result.Add(state); missing.Remove(id);
                if (missing.Count == 0) break;
            }
            return result;
        }

        /// <summary>
        /// A private snapshot includes the complete roster without acknowledging any
        /// room broadcast. Normal polls rotate fairly and refresh each group's state
        /// on a wall-clock deadline, including while gameplay is paused.
        /// </summary>
        public static List<GroupState> Collect(bool forceFull)
        {
            var result = new List<GroupState>();
            LastCollectedNeedsReliable = forceFull;
            if (!_bound) { if (!forceFull) LastSent = 0; return result; }
            List<object> all = Gather();
            BeginMembershipScan(all);
            if (forceFull)
            {
                foreach (object group in all)
                {
                    GroupState state = Describe(group, true);
                    if (state != null && !string.IsNullOrEmpty(state.Id)) result.Add(state);
                }
                PruneMembershipWatches();
                return result;
            }
            float now = UnityEngine.Time.unscaledTime;
            int cap = Math.Min(ushort.MaxValue, Math.Max(0, MaxPerMessage));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (object group in all)
            {
                try
                {
                    string id = _id.GetValue(group, null) as string;
                    if (!string.IsNullOrEmpty(id)) seen.Add(id);
                }
                catch (Exception) { }
            }
            var retired = new List<string>();
            foreach (KeyValuePair<string, GroupState> known in KnownGroups)
            {
                if (seen.Contains(known.Key)) continue;
                if (known.Value.Members > 0)
                {
                    if (result.Count >= cap) continue;
                    GroupState previous = known.Value;
                    result.Add(new GroupState { Id = previous.Id, Draft = previous.Draft,
                        Handle = previous.Handle, Owner = previous.Owner, X = previous.X, Z = previous.Z });
                    LastCollectedNeedsReliable = true;
                }
                retired.Add(known.Key);
            }
            foreach (string id in retired)
            { KnownGroups.Remove(id); LastSentState.Remove(id); LastSentAt.Remove(id); FastMovingGroups.Remove(id); }
            if (all.Count == 0)
            {
                _cursor = 0; LastSent = result.Count;
                PruneMembershipWatches();
                return result;
            }
            int start = _cursor >= 0 && _cursor < all.Count ? _cursor : 0;
            int examined = 0;
            for (; examined < all.Count && result.Count < cap; examined++)
            {
                GroupState state = Describe(all[(start + examined) % all.Count], false);
                if (state == null || string.IsNullOrEmpty(state.Id)) continue;
                GroupState prev;
                LastSentState.TryGetValue(state.Id, out prev);
                float sentAt;
                bool refresh = !LastSentAt.TryGetValue(state.Id, out sentAt)
                    || now - sentAt >= FullResyncSeconds || now < sentAt;
                bool positionChanged = prev != null
                    && (Math.Abs(NetFixed.FromMeters(state.X) - NetFixed.FromMeters(prev.X)) > MoveEpsilonCm
                        || Math.Abs(NetFixed.FromMeters(state.Z) - NetFixed.FromMeters(prev.Z)) > MoveEpsilonCm);
                bool stopped = prev != null && !positionChanged && FastMovingGroups.Contains(state.Id);
                if (!ShouldSend(state, prev, refresh) && !stopped) continue;
                result.Add(state);
                if (RequiresReliable(state, prev) || stopped) LastCollectedNeedsReliable = true;
                if (LastCollectedNeedsReliable) FastMovingGroups.Remove(state.Id);
                else if (positionChanged) FastMovingGroups.Add(state.Id);
                // Store a copy: Describe() hands out a fresh object each collect, and the
                // cache must not be mutated by the guest-side Apply() path.
                LastSentState[state.Id] = new GroupState
                {
                    Id = state.Id, Draft = state.Draft, X = state.X, Z = state.Z,
                    Members = state.Members, Handle = state.Handle, Owner = state.Owner,
                    Name = state.Name,
                    CharacterIds = (string[])state.CharacterIds.Clone(),
                    MembershipRevision = state.MembershipRevision,
                    MembershipEventsTracked = state.MembershipEventsTracked
                };
                LastSentAt[state.Id] = now;
            }
            _cursor = (start + examined) % all.Count;
            LastSent = result.Count;
            PruneMembershipWatches();
            return result;
        }

        private static bool RequiresReliable(GroupState next, GroupState previous)
        {
            if (next == null || previous == null) return true;
            if (next.Members <= 0 || previous.Members <= 0) return true;
            if (next.Members != previous.Members || next.Handle != previous.Handle
                || next.MembershipRevision != previous.MembershipRevision
                || next.MembershipEventsTracked != previous.MembershipEventsTracked
                || !string.Equals(next.Id, previous.Id, StringComparison.Ordinal)
                || !string.Equals(next.Draft, previous.Draft, StringComparison.Ordinal)
                || !string.Equals(next.Owner, previous.Owner, StringComparison.Ordinal)
                || !string.Equals(next.Name, previous.Name, StringComparison.Ordinal)) return true;
            return !SameIdentities(next.CharacterIds ?? new string[0],
                previous.CharacterIds ?? new string[0]);
        }

        private static void BeginMembershipScan(List<object> groups)
        {
            if (_membershipGeneration == long.MaxValue) _membershipGeneration = 0;
            _membershipGeneration++;
            foreach (object group in groups) Membership(group).SeenGeneration = _membershipGeneration;
        }

        private static MembershipWatch Membership(object group)
        {
            MembershipWatch watch;
            if (MembershipWatches.TryGetValue(group, out watch)) return watch;
            watch = new MembershipWatch { Listener = new MembershipListener(group), SeenGeneration = _membershipGeneration };
            SubscribeMembership(group, watch, "CharactersNumberChanged", "CountChanged", out watch.CountEvent, out watch.CountHandler);
            SubscribeMembership(group, watch, "OnCharactersSwaped", "Swapped", out watch.SwapEvent, out watch.SwapHandler);
            watch.EventsTracked = watch.CountEvent != null && watch.SwapEvent != null
                && watch.CountHandler != null && watch.SwapHandler != null;
            MembershipWatches.Add(group, watch);
            return watch;
        }

        private static void SubscribeMembership(object group, MembershipWatch watch, string eventName,
                                                string callbackName, out EventInfo eventInfo, out Delegate handler)
        {
            eventInfo = null; handler = null;
            try
            {
                eventInfo = group.GetType().GetEvent(eventName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo callback = watch.Listener.GetType().GetMethod(callbackName, BindingFlags.Public | BindingFlags.Instance);
                if (eventInfo == null || callback == null || eventInfo.EventHandlerType == null) return;
                handler = Delegate.CreateDelegate(eventInfo.EventHandlerType, watch.Listener, callback, false);
                if (handler == null) return;
                eventInfo.AddEventHandler(group, handler);
            }
            catch (Exception) { eventInfo = null; handler = null; }
        }

        private static void InvalidateMembership(object group)
        {
            MembershipWatch watch;
            if (group == null || !MembershipWatches.TryGetValue(group, out watch)) return;
            watch.Dirty = true;
            unchecked { watch.ChangeVersion++; }
        }

        internal static bool SameIdentities(string[] left, string[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
            return true;
        }

        public static void ForgetNativeGroup(object group)
        {
            MembershipWatch watch;
            if (group == null || !MembershipWatches.TryGetValue(group, out watch)) return;
            try { if (watch.CountEvent != null && watch.CountHandler != null) watch.CountEvent.RemoveEventHandler(group, watch.CountHandler); }
            catch (Exception) { }
            try { if (watch.SwapEvent != null && watch.SwapHandler != null) watch.SwapEvent.RemoveEventHandler(group, watch.SwapHandler); }
            catch (Exception) { }
            UnindexMembers(watch);
            MembershipWatches.Remove(group);
            if (watch.Ready && GroupsById.TryGetValue(watch.Id, out object current) && ReferenceEquals(current, group))
                GroupsById.Remove(watch.Id);
        }

        private static void PruneMembershipWatches()
        {
            RetiredMembershipGroups.Clear();
            foreach (KeyValuePair<object, MembershipWatch> pair in MembershipWatches)
                if (pair.Value.SeenGeneration != _membershipGeneration) RetiredMembershipGroups.Add(pair.Key);
            foreach (object group in RetiredMembershipGroups)
            {
                ForgetNativeGroup(group);
                NetHost.ForgetGroup(group);
            }
            RetiredMembershipGroups.Clear();
        }

        private static void ClearMembershipWatches()
        {
            foreach (KeyValuePair<object, MembershipWatch> pair in MembershipWatches)
            {
                try { if (pair.Value.CountEvent != null && pair.Value.CountHandler != null) pair.Value.CountEvent.RemoveEventHandler(pair.Key, pair.Value.CountHandler); }
                catch (Exception) { }
                try { if (pair.Value.SwapEvent != null && pair.Value.SwapHandler != null) pair.Value.SwapEvent.RemoveEventHandler(pair.Key, pair.Value.SwapHandler); }
                catch (Exception) { }
            }
            MembershipWatches.Clear(); HostMembers.Clear(); GroupsById.Clear(); RetiredMembershipGroups.Clear(); _membershipGeneration = 0; _squadsLookupDone = false;
        }

        private static Type _squadsControllerType;
        private static PropertyInfo _squadsProperty;
        private static bool _squadsLookupDone;

        private static List<object> Gather()
        {
            var all = new List<object>();
            var seen = new HashSet<object>(GroupReferences.Instance);
            if (!_bound) return all;
            object controller = GameBridge.Resolve("Gameplay.Units.Enemy.GroupsController");
            IEnumerable groups = null;
            try { groups = controller == null ? null : _groups.GetValue(controller, null) as IEnumerable; }
            catch (Exception) { groups = null; }
            if (groups != null)
                foreach (object g in groups)
                    if (GameBridge.Alive(g) && seen.Add(g)) all.Add(g);

            // the player's own squads may be tracked by a separate controller
            try
            {
                // The type and property lookup used to run on every Gather(), and Gather()
                // runs at the squad send rate plus every baseline and resync pass.
                if (!_squadsLookupDone)
                {
                    _squadsControllerType = ReflectionUtil.FindType("Gameplay.Units.SquadsController");
                    _squadsProperty = _squadsControllerType == null ? null
                        : _squadsControllerType.GetProperty("Squads", BindingFlags.Public | BindingFlags.Instance);
                    _squadsLookupDone = true;
                }
                Type squadsType = _squadsControllerType;
                PropertyInfo prop = _squadsProperty;
                object squadsController = squadsType == null ? null
                    : GameBridge.Resolve("Gameplay.Units.SquadsController");
                IEnumerable squads = prop == null || squadsController == null
                    ? null : prop.GetValue(squadsController, null) as IEnumerable;
                if (squads != null)
                {
                    foreach (object s in squads)
                    {
                        if (GameBridge.Alive(s) && seen.Add(s)) all.Add(s);
                    }
                }
            }
            catch (Exception) { }
            return all;
        }

        private sealed class GroupReferences : IEqualityComparer<object>
        {
            internal static readonly GroupReferences Instance = new GroupReferences();
            public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
            public int GetHashCode(object value) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value); }
        }

        public static IEnumerable<NetMessage> BaselineStream()
        {
            if (!_bound) yield break;
            List<object> all = Gather(); BeginMembershipScan(all);
            try
            {
                var batch = new List<GroupState>(); int visited = 0;
                int cap = Math.Min(ushort.MaxValue, Math.Max(1, MaxPerMessage));
                foreach (object group in all)
                {
                    GroupState state = null;
                    foreach (bool step in DescribeSteps(group, value => state = value, true)) yield return null;
                    if (state != null) batch.Add(state);
                    if (batch.Count == cap) { yield return NetCmd.EncGroups(batch); batch.Clear(); }
                    if (++visited == 128) { visited = 0; yield return null; }
                }
                if (batch.Count > 0) yield return NetCmd.EncGroups(batch);
            }
            finally { PruneMembershipWatches(); }
        }

        private static IEnumerable<bool> DescribeSteps(object group, Action<GroupState> completed, bool forceMembershipRefresh)
        {
            MembershipWatch watch = Membership(group);
            watch.SeenGeneration = _membershipGeneration;
            GroupState state = DescribeHeader(group); if (state == null) yield break;
            if (watch.Ready && watch.EventsTracked && !watch.Dirty && !forceMembershipRefresh)
            {
                state.Members = watch.Count; state.CharacterIds = watch.CharacterIds;
                state.MembershipRevision = watch.Revision; state.MembershipEventsTracked = true;
                KnownGroups[state.Id] = state; completed(state); yield break;
            }
            long changeVersion = watch.ChangeVersion;
            IEnumerable people = null;
            try { people = _characters.GetValue(group, null) as IEnumerable; }
            catch (Exception) { }
            var snapshot = new List<object>();
            ICollection list = people as ICollection;
            if (list != null)
            {
                var copied = new object[list.Count]; list.CopyTo(copied, 0);
                for (int i = 0; i < copied.Length; i++) snapshot.Add(copied[i]);
            }
            else if (people != null) foreach (object person in people) snapshot.Add(person);
            var identities = new List<string>(); int visited = 0;
            for (int i = 0; i < snapshot.Count; i++)
            {
                object person = snapshot[i];
                string id = GameBridge.Member(person, "Id") as string;
                if (!string.IsNullOrEmpty(id))
                {
                    // Keep the identified bodies aligned with the wire list even when an ID is missing.
                    snapshot[identities.Count] = person;
                    identities.Add(id);
                }
                if (++visited == 128) { visited = 0; yield return true; }
            }
            // Native retirement or reset can invalidate this watch while the baseline yields.
            MembershipWatch current;
            if (!GameBridge.Alive(group) || !MembershipWatches.TryGetValue(group, out current)
                || !ReferenceEquals(current, watch)) yield break;
            string[] next = identities.ToArray();
            bool changed = !watch.Ready || watch.Count != snapshot.Count || !SameIdentities(watch.CharacterIds, next);
            UnindexMembers(watch);
            for (int i = 0; i < next.Length; i++)
                HostMembers[next[i]] = new HostMember { Watch = watch, Person = snapshot[i] };
            watch.Count = snapshot.Count; watch.CharacterIds = next; watch.Ready = true;
            // Baselines yield between chunks. Events since the snapshot was taken
            // must survive this commit so the next poll reads the new membership.
            watch.Dirty = watch.ChangeVersion != changeVersion;
            if (changed) { if (watch.Revision == long.MaxValue) watch.Revision = 0; watch.Revision++; }
            watch.Id = state.Id; GroupsById[state.Id] = group;
            state.Members = watch.Count; state.CharacterIds = watch.CharacterIds;
            state.MembershipRevision = watch.Revision; state.MembershipEventsTracked = watch.EventsTracked;
            KnownGroups[state.Id] = state; completed(state);
        }

        private static GroupState Describe(object group)
        { return Describe(group, false); }

        private static GroupState Describe(object group, bool forceMembershipRefresh)
        { GroupState state = null; foreach (bool step in DescribeSteps(group, value => state = value, forceMembershipRefresh)) { } return state; }

        private static GroupState DescribeHeader(object group)
        {
            try
            {
                string id = _id.GetValue(group, null) as string;
                if (string.IsNullOrEmpty(id)) return null;
                float x, z;
                if (!ReadPosition(group, out x, out z)) return null;
                string draft = null;
                try { draft = _type == null ? null : _type.GetValue(group, null) as string; }
                catch (Exception) { }
                int handle = NetHost.HandleOf(group);
                var state = new GroupState
                {
                    Id = id,
                    Draft = draft,
                    X = x,
                    Z = z,
                    Handle = handle,
                    Owner = NetCoop.OwnerOfSquad(handle),
                    Name = GameBridge.Member(group, "GroupName") as string
                };
                return state;
            }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------ guest side

        // One main-thread receive burst. Membership, ownership, vision, pending
        // retries and sequence barriers run in wire order. Only native pathfinding
        // waits: starting the superseded paths repeatedly resets GroupMovement.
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
                    GroupState state = item.Value.State;
                    if (PendingGroups.ContainsKey(item.Key)
                        || !ReferenceEquals(ByHostId(item.Key), item.Value.Group)) continue;
                    if (state.Handle != 0 && (!ReferenceEquals(ByHandle(state.Handle), item.Value.Group)
                        || !string.IsNullOrEmpty(state.Owner) && !NetCoop.OwnsSquad(state.Owner, state.Handle))) continue;
                    Follow(state);
                }
            }
            finally { Movements.Clear(); }
        }

        private static bool FollowOrBatch(GroupState state, object group)
        {
            if (_batchingMovement)
            {
                FollowTarget heard;
                if (state.FastSequence != 0U &&
                    (!FollowTargets.TryGetValue(state.Id, out heard) || heard.Prediction == null))
                {
                    Movements[state.Id] = new BatchedMovement { Group = group, State = state };
                    return true;
                }
                Movements.Remove(state.Id);
            }
            return Follow(state);
        }

        /// <summary>
        /// Give our own groups the host's destinations; create the ones we do not have.
        /// Returns how many groups are now following the host.
        /// </summary>
        public static int Apply(List<GroupState> states)
        {
            return Apply(states, null);
        }

        internal static int Apply(List<GroupState> states, List<GroupState> accepted)
        {
            if (accepted != null) accepted.Clear();
            if (!_bound || states == null) return 0;
            if (Index.Count == 0) RebuildIndex();
            int followed = 0;
            for (int i = 0; i < states.Count; i++)
            {
                GroupState state = states[i];
                if (state == null || string.IsNullOrEmpty(state.Id)) continue;
                // Waiting for the builder or roster must not let an older packet
                // replace this group's pending update. Allow the retry itself.
                uint previous;
                if (AppliedFastSequences.TryGetValue(state.Id, out previous) && IsStale(state, previous)) continue;
                GroupState waiting;
                if (PendingGroups.TryGetValue(state.Id, out waiting) && !ReferenceEquals(waiting, state)
                    && IsStale(state, SequenceOf(waiting))) continue;
                if (accepted != null) accepted.Add(state);
                object group;
                if (state.Members <= 0)
                {
                    if (Index.TryGetValue(state.Id, out group) && GameBridge.Alive(group))
                    {
                        if (!string.IsNullOrEmpty(state.Owner))
                        {
                            if (!ReconcileMembers(state, group)) { PendingGroups[state.Id] = state; continue; }
                        }
                        else if (!Reconcile(state, group)) { PendingGroups[state.Id] = state; continue; }
                    }
                    Forget(state.Id, null);
                    RecordFastApplied(state);
                    continue;
                }
                if (!Index.TryGetValue(state.Id, out group) || !GameBridge.Alive(group))
                {
                    Forget(state.Id, null);
                    group = Spawn(state);
                    if (group == null) { PendingGroups[state.Id] = state; continue; }
                    Index[state.Id] = group;
                }
                PendingGroups.Remove(state.Id);
                NetVision.NoteGroup(state.Id, group);
                if (state.Handle != 0)
                {
                    IndexHandle(state.Handle, state.Id, group);
                    // Mirror the host's ownership table locally, so this machine can name
                    // players, colour squads and refuse orders aimed at somebody else.
                    if (!string.IsNullOrEmpty(state.Owner))
                        NetCoop.NoteSquadOwner(state.Handle, state.Owner);
                }
                if (!string.IsNullOrEmpty(state.Owner))
                {
                    if (state.Name != null && !SetName(group, state.Name))
                    { PendingGroups[state.Id] = state; continue; }
                    if (!ReconcileMembers(state, group)) { PendingGroups[state.Id] = state; continue; }
                }
                else if (state.CharacterIds != null && state.CharacterIds.Length > 0)
                {
                    if (!ReconcileNpcMembers(state, group)) { PendingGroups[state.Id] = state; continue; }
                }
                else if (!Reconcile(state, group)) { PendingGroups[state.Id] = state; continue; }
                NetVision.NoteMembers(group, HasPartialMembership(state) ? state.CharacterIds : null);
                if (FollowOrBatch(state, group)) followed++;
                RecordFastApplied(state);
            }
            _driven = followed;
            return followed;
        }

        private static uint SequenceOf(GroupState state)
        {
            return state.FastSequence == 0U ? state.FastWatermark : state.FastSequence;
        }

        private static bool IsStale(GroupState state, uint previous)
        {
            // Ordered corrections can share a watermark. Reliable retirements
            // still apply even if a live frame has overtaken them.
            return state.FastSequence == 0U
                ? state.Members > 0 && IsNewerFastSequence(previous, state.FastWatermark)
                : !IsNewerFastSequence(state.FastSequence, previous);
        }

        private static void RecordFastApplied(GroupState state)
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
            if (PendingGroups.Count > 0)
                Apply(NetSync.PendingBatch(PendingGroups, MaxPerMessage, ref _pendingCursor));
            SettleFollowTargets();
        }

        private static bool HasPartialMembership(GroupState state)
        {
            return state != null && state.Members > 0 && state.CharacterIds != null
                && state.CharacterIds.Length > 0 && state.CharacterIds.Length < state.Members;
        }

        private static bool ReconcileNpcMembers(GroupState state, object group)
        {
            bool partial = HasPartialMembership(state);
            if (state.CharacterIds == null || (!partial && state.CharacterIds.Length != state.Members)) return false;
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in state.CharacterIds)
                if (string.IsNullOrEmpty(id) || !wanted.Add(id)) return false;
            try
            {
                IList people = _characters.GetValue(group, null) as IList;
                if (people == null) return false;
                Dictionary<string, object> members;
                if (!GroupCharacters.TryGetValue(state.Id, out members))
                    GroupCharacters[state.Id] = members = new Dictionary<string, object>(StringComparer.Ordinal);
                var stale = new List<string>();
                foreach (var member in members)
                    if (!GameBridge.Alive(member.Value) || !people.Contains(member.Value)) stale.Add(member.Key);
                foreach (string id in stale) RemoveCharacterAlias(members, id);

                var used = new HashSet<object>(members.Values);
                foreach (string id in state.CharacterIds)
                {
                    if (members.ContainsKey(id)) continue;
                    object match = null;
                    foreach (object person in people)
                        if (GameBridge.Alive(person) && !used.Contains(person)
                            && string.Equals(GameBridge.Member(person, "Id") as string, id, StringComparison.Ordinal))
                        { match = person; break; }
                    if (match == null) continue;
                    members[id] = match; CharacterAliases[id] = match; used.Add(match);
                }
                foreach (string id in state.CharacterIds)
                {
                    if (members.ContainsKey(id)) continue;
                    foreach (object person in people)
                    {
                        if (!GameBridge.Alive(person) || used.Contains(person)) continue;
                        members[id] = person; CharacterAliases[id] = person; used.Add(person); break;
                    }
                }

                var keep = new HashSet<object>();
                foreach (string id in state.CharacterIds)
                { object person; if (members.TryGetValue(id, out person)) keep.Add(person); }
                var remove = new List<object>();
                if (!partial)
                    foreach (object person in people) if (!keep.Contains(person)) remove.Add(person);
                int missing = 0;
                foreach (string id in state.CharacterIds) if (!members.ContainsKey(id)) missing++;
                if (missing > 0)
                {
                    // GroupBuilder owns character construction and equipment. Transfer
                    // only its new members so existing survivors keep their native body.
                    object additions = Spawn(new GroupState { Id = state.Id, Draft = state.Draft,
                        X = state.X, Z = state.Z, Members = missing });
                    if (!GameBridge.Alive(additions)) return false;
                    IEnumerable added = _characters.GetValue(additions, null) as IEnumerable;
                    var replacements = new List<object>();
                    if (added != null)
                        foreach (object person in added) if (GameBridge.Alive(person)) replacements.Add(person);
                    int next = 0;
                    foreach (string id in state.CharacterIds)
                    {
                        if (members.ContainsKey(id) || next >= replacements.Count) continue;
                        object person = replacements[next++];
                        AssignGroup(person, group);
                        members[id] = person; CharacterAliases[id] = person;
                    }
                }
                // Adding first preserves native OnEmpty/Swarm retirement ordering
                // when the authoritative group replaces every member at once.
                int limit = TrimCount(remove.Count, 0, TrimPerTick);
                for (int i = 0; i < limit; i++)
                {
                    if (!KillOne(remove[i])) return false;
                    _trimmed++;
                    stale.Clear();
                    foreach (var member in members)
                        if (ReferenceEquals(member.Value, remove[i])) stale.Add(member.Key);
                    foreach (string id in stale) RemoveCharacterAlias(members, id);
                }
                if (remove.Count > limit) return false;
                foreach (string id in state.CharacterIds) if (!members.ContainsKey(id)) return false;
                return true;
            }
            catch (Exception e)
            { ModPackLog.Warn("group identities: " + (e.InnerException ?? e).Message); return false; }
        }

        private static void RemoveCharacterAlias(Dictionary<string, object> members, string id)
        {
            object previous, current;
            if (members.TryGetValue(id, out previous) && CharacterAliases.TryGetValue(id, out current)
                && ReferenceEquals(previous, current)) CharacterAliases.Remove(id);
            members.Remove(id);
        }

        public static object FindCharacter(string id)
        {
            object person;
            if (string.IsNullOrEmpty(id) || !CharacterAliases.TryGetValue(id, out person)) return null;
            if (GameBridge.Alive(person)) return person;
            CharacterAliases.Remove(id);
            return null;
        }

        public const int MaxNameLength = 256;

        public static bool ValidName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength) return false;
            foreach (char c in name) if (char.IsControl(c)) return false;
            return true;
        }

        public static bool SetName(object group, string name)
        {
            if (!GameBridge.Alive(group) || !ValidName(name)) return false;
            name = name.Trim().Replace('<', '\uff1c').Replace('>', '\uff1e');
            if (string.Equals(GameBridge.Member(group, "GroupName") as string, name, StringComparison.Ordinal)) return true;
            MethodInfo rename = group.GetType().GetMethod("SetGroupName",
                BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string) }, null);
            if (rename == null) return false;
            NetOrders.BeginMirror();
            try { rename.Invoke(group, new object[] { name }); NetPlayerView.Invalidate(); return true; }
            finally { NetOrders.EndMirror(); }
        }

        private static bool ReconcileMembers(GroupState state, object group)
        {
            bool partial = HasPartialMembership(state);
            if (state.CharacterIds == null || (!partial && state.CharacterIds.Length != state.Members)) return false;
            try
            {
                IList list = _characters.GetValue(group, null) as IList;
                if (list == null) return false;
                var ordered = new List<object>();
                var wanted = new HashSet<object>();
                foreach (string id in state.CharacterIds)
                {
                    object person = NetUnits.Find(id);
                    if (person == null || !wanted.Add(person)) return false;
                    ordered.Add(person);
                }
                var previous = new List<object>();
                foreach (object person in list) previous.Add(person);
                // Add replacements before detaching old members so the native group
                // never becomes empty halfway through a same-size roster change.
                foreach (object person in ordered)
                    if (!list.Contains(person)) TransferMember(person, group);
                if (!partial)
                    foreach (object person in previous)
                        if (!wanted.Contains(person)) AssignGroup(person, null);
                if (ordered.Count == 0)
                {
                    // Already empty before this state: a transfer took the last member
                    // without the native retirement. The host now reports no members.
                    if (previous.Count == 0) RetireEmptyGroup(group);
                    return true;
                }
                RestoreOrder(group, list, ordered, wanted);
                return true;
            }
            catch (Exception e)
            { ModPackLog.Warn("group members: " + (e.InnerException ?? e).Message); return false; }
        }

        private static void AssignGroup(object person, object group)
        {
            MethodInfo assign = person.GetType().GetMethod("AssignGroup", BindingFlags.Instance | BindingFlags.Public);
            if (assign == null) throw new MissingMethodException("Character.AssignGroup");
            var args = new object[assign.GetParameters().Length];
            args[0] = group; args[1] = true;
            for (int i = 2; i < args.Length; i++) args[i] = assign.GetParameters()[i].DefaultValue;
            assign.Invoke(person, args);
        }

        private static void TransferMember(object person, object group)
        {
            // Native drag-and-drop detaches with ignoreEmpty first: a swap leaves both
            // squads empty for an instant and neither may be retired in between.
            object previous = GameBridge.Member(person, "Group");
            if (previous != null && !ReferenceEquals(previous, group) && _removeCharacter != null)
            {
                try { _removeCharacter.Invoke(previous, new[] { person, (object)true, (object)true }); }
                catch (Exception e) { ModPackLog.Warn("group transfer: " + (e.InnerException ?? e).Message); }
            }
            AssignGroup(person, group);
        }

        private static void RestoreOrder(object group, IList list, List<object> ordered, HashSet<object> wanted)
        {
            if (_swapMembers == null || ordered.Count < 2 || list.Count < 2) return;
            // Slots the authoritative roster names; members hidden by fog keep theirs.
            var slots = new List<int>();
            for (int i = 0; i < list.Count; i++) if (wanted.Contains(list[i])) slots.Add(i);
            if (slots.Count != ordered.Count) return;
            for (int k = 0; k < slots.Count; k++)
            {
                if (ReferenceEquals(list[slots[k]], ordered[k])) continue;
                int found = -1;
                for (int j = k + 1; j < slots.Count; j++)
                    if (ReferenceEquals(list[slots[j]], ordered[k])) { found = slots[j]; break; }
                if (found < 0) continue;
                _swapMembers.Invoke(group, new[] { list[slots[k]], list[found] });
            }
        }

        private static void RetireEmptyGroup(object group)
        {
            if (_retireEmpty == null || !GameBridge.Alive(group)) return;
            try { _retireEmpty.Invoke(group, null); }
            catch (Exception e) { ModPackLog.Warn("group retirement: " + (e.InnerException ?? e).Message); }
        }

        /// <summary>
        /// Keep the squad equal to the host's strength. People the host has lost are
        /// killed here too, through the game's own Kill, so the death animation and the
        /// drop are the game's - not a silent disappearance.
        /// </summary>
        private static bool Reconcile(GroupState state, object group)
        {
            if (!GameBridge.Alive(group) || _characters == null) return false;
            try
            {
                IList list = _characters.GetValue(group, null) as IList;
                if (list == null) return false;
                int local = list.Count;
                if (state.Members <= 0)
                {
                    if (local > 0 && _killAll != null)
                    {
                        _killAll.Invoke(group, new[] { Reason(_killAll) });
                        _wiped++;
                    }
                    return list.Count == 0;
                }
                int remove = TrimCount(local, state.Members, TrimPerTick);
                for (int i = 0; i < remove && list.Count > state.Members; i++)
                {
                    object victim = list[list.Count - 1];
                    if (!KillOne(victim))
                    {
                        if (_removeCharacter == null) break;
                        _removeCharacter.Invoke(group, new[] { victim, (object)true, (object)true });
                    }
                    _trimmed++;
                }
                return list.Count <= state.Members;
            }
            catch (Exception e)
            { ModPackLog.Warn("group retirement: " + (e.InnerException ?? e).Message); return false; }
        }

        private static bool KillOne(object character)
        {
            if (character == null || _characterKill == null) return false;
            try
            {
                _characterKill.Invoke(character, new[] { Reason(_characterKill) });
                return true;
            }
            catch (Exception) { return false; }
        }

        private static object Reason(MethodInfo method)
        {
            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length == 0) return null;
            Type t = ps[0].ParameterType;
            try { return Enum.Parse(t, "Enemy"); }
            catch (Exception) { return Enum.ToObject(t, 0); }
        }

        /// <summary>How many members to take away this tick. Pure, so it is asserted.</summary>
        public static int TrimCount(int local, int host, int cap)
        {
            if (host < 0 || local <= host) return 0;
            int over = local - host;
            if (cap > 0 && over > cap) return cap;
            return over;
        }

        private static bool Follow(GroupState state)
        {
            float now = UnityEngine.Time.unscaledTime;
            FollowTarget heard;
            if (!FollowTargets.TryGetValue(state.Id, out heard))
                FollowTargets[state.Id] = heard = new FollowTarget();
            if (!heard.HasPosition || NetFixed.FromMeters(heard.X) != NetFixed.FromMeters(state.X)
                || NetFixed.FromMeters(heard.Z) != NetFixed.FromMeters(state.Z))
            {
                heard.HasPosition = true;
                heard.X = state.X;
                heard.Z = state.Z;
                heard.StableSince = now;
            }
            else if (now < heard.StableSince) heard.StableSince = now;
            LocalMove previous = heard.Prediction;
            if (previous != null && (previous.Owner != state.Owner || previous.Handle != state.Handle))
            {
                heard.Prediction = null;
                if (ReferenceEquals(previous.Group, Index[state.Id])
                    && NetOrders.WithdrawGroundOrder(previous.Group, previous.Order)) LastTarget.Remove(state.Id);
            }
            if (heard.Queued.Count > 0
                && (heard.Queued[0].Owner != state.Owner || heard.Queued[0].Handle != state.Handle))
            {
                foreach (LocalMove queued in heard.Queued)
                    if (ReferenceEquals(queued.Group, Index[state.Id]))
                        NetOrders.WithdrawGroundOrder(queued.Group, queued.Order);
                heard.Queued.Clear();
            }
            if (HoldingMove(heard, now)) { ScheduleSettle(state.Id, heard); return true; }
            float lastX, lastZ;
            bool hasLast = LastTargetOf(state.Id, out lastX, out lastZ);
            if (!ShouldIssueMove(lastX, lastZ, state.X, state.Z, hasLast))
            {
                if (Settled(heard, lastX, lastZ)) Unsettled.Remove(state.Id);
                else ScheduleSettle(state.Id, heard);
                return true;
            }
            return MoveMirror(state.Id, Index[state.Id], heard);
        }

        private static bool MoveMirror(string id, object group, FollowTarget heard)
        {
            try
            {
                _moveTo.Invoke(group, new[] { NewVector(heard.X, 0f, heard.Z) });
                LastTarget[id] = new[] { heard.X, heard.Z };
                Unsettled.Remove(id);
                _ordered++;
                return true;
            }
            catch (Exception) { ScheduleSettle(id, heard); return false; }
        }

        private static void ClearFollowTargets()
        {
            FollowTargets.Clear();
            Unsettled.Clear();
            _nextSettleAt = float.PositiveInfinity;
        }

        private static bool Settled(FollowTarget heard, float x, float z)
        {
            return Math.Abs(NetFixed.FromMeters(heard.X) - NetFixed.FromMeters(x)) <= SettleEpsilonCm
                && Math.Abs(NetFixed.FromMeters(heard.Z) - NetFixed.FromMeters(z)) <= SettleEpsilonCm;
        }

        // Retain the last sample for prediction/rollback, but only wake groups
        // that still need a short final path or an active local order check.
        private static void ScheduleSettle(string id, FollowTarget heard)
        {
            if (!heard.HasPosition && heard.Prediction == null) return;
            Unsettled.Add(id);
            float due = heard.HasPosition ? heard.StableSince + SettleDelaySeconds : heard.Prediction.Until;
            _nextSettleAt = Math.Min(_nextSettleAt, due);
        }

        private static void SettleFollowTargets()
        {
            if (!_bound || Unsettled.Count == 0 || _moveTo == null) return;
            float now = UnityEngine.Time.unscaledTime;
            if (now < _nextSettleAt) return;
            _nextSettleAt = float.PositiveInfinity;
            SettleWindow.AddRange(Unsettled);
            Unsettled.Clear();
            foreach (string id in SettleWindow)
            {
                FollowTarget heard;
                if (!FollowTargets.TryGetValue(id, out heard)) continue;
                if (!heard.HasPosition)
                {
                    if (heard.Prediction != null && now >= heard.Prediction.Until) heard.Prediction = null;
                    ScheduleSettle(id, heard);
                    continue;
                }
                if (now < heard.StableSince
                    || now - heard.StableSince < SettleDelaySeconds || HoldingMove(heard, now))
                { ScheduleSettle(id, heard); continue; }
                object group;
                if (!Index.TryGetValue(id, out group) || !GameBridge.Alive(group)) continue;
                float lastX, lastZ;
                if (LastTargetOf(id, out lastX, out lastZ) && Settled(heard, lastX, lastZ)) continue;
                MoveMirror(id, group, heard);
            }
            SettleWindow.Clear();
        }

        /// <summary>Last destination we sent a group to (host id). Asserted offline.</summary>
        public static bool LastTargetOf(string id, out float x, out float z)
        {
            float[] pair;
            if (LastTarget.TryGetValue(id ?? "", out pair) && pair != null && pair.Length == 2)
            {
                x = pair[0];
                z = pair[1];
                return true;
            }
            x = z = 0f;
            return false;
        }

        /// <summary>
        /// Map the host's order handle onto our own copy of that group. This is what lets
        /// the guest carry out its own orders immediately instead of waiting a round trip.
        /// </summary>
        public static void IndexHandle(int handle, string id, object group)
        {
            if (handle == 0 || group == null) return;
            object current;
            string currentId;
            if (ByHandleMap.TryGetValue(handle, out current) && ReferenceEquals(current, group)
                && HandleIds.TryGetValue(handle, out currentId) && currentId == id) return;
            var previous = new List<int>();
            foreach (var pair in HandleIds)
                if (pair.Value == id && pair.Key != handle) previous.Add(pair.Key);
            foreach (int old in previous) { HandleIds.Remove(old); ByHandleMap.Remove(old); }
            ByHandleMap[handle] = group;
            if (!string.IsNullOrEmpty(id)) HandleIds[handle] = id;
        }

        // Group frames contain the host's current position, not the order's destination.
        // Keep recording them while a native click gets started, including after an ACK
        // that can overtake the first movement sample. No packet can extend this budget.
        internal static LocalMove BeginLocalMove(int handle, object order, bool queued)
        {
            string id;
            if (order == null || !NetPatches.GuestCommandsReady || !HandleIds.TryGetValue(handle, out id)
                || string.IsNullOrEmpty(id)) return null;
            object group = ByHandle(handle);
            string owner = NetPatches.CurrentSeat;
            if (group == null || !ReferenceEquals(ByHostId(id), group) || !NetCoop.OwnsSquad(owner, handle)) return null;
            float now = UnityEngine.Time.unscaledTime;
            var move = new LocalMove { Id = id, Handle = handle, Owner = owner, Group = group, Order = order,
                Waiting = queued && !ReferenceEquals(GameBridge.Member(group, "CurrentOrder")
                    ?? GameBridge.Member(group, "FirstOrder"), order),
                Started = now, Until = now + .5f };
            FollowTarget heard;
            if (!FollowTargets.TryGetValue(id, out heard)) FollowTargets[id] = heard = new FollowTarget();
            if (move.Waiting)
            {
                // Keep the queued order so it can be guarded once the native queue starts it.
                object queue = QueueOf(group);
                for (int i = heard.Queued.Count - 1; i >= 0; i--)
                    if (!NetOrders.ContainsOrder(queue, heard.Queued[i].Order)) heard.Queued.RemoveAt(i);
                if (!heard.Queued.Contains(move)) heard.Queued.Add(move);
            }
            else
            {
                heard.Prediction = move;
                ScheduleSettle(id, heard);
            }
            return move;
        }

        internal static LocalMove CurrentLocalMove(int handle)
        {
            string id;
            FollowTarget heard;
            if (!HandleIds.TryGetValue(handle, out id) || !FollowTargets.TryGetValue(id, out heard)) return null;
            if (heard.Prediction == null) heard.Prediction = StartedQueuedMove(heard, UnityEngine.Time.unscaledTime);
            return heard.Prediction;
        }

        private static bool HoldingMove(FollowTarget heard, float now)
        {
            LocalMove move = heard.Prediction;
            if (move == null)
            {
                move = heard.Prediction = StartedQueuedMove(heard, now);
                if (move == null) return false;
            }
            if (now >= move.Started && NetPatches.GuestCommandsReady && NetPatches.CurrentSeat == move.Owner
                && NetCoop.OwnsSquad(move.Owner, move.Handle) && ReferenceEquals(ByHandle(move.Handle), move.Group))
            {
                object current = GameBridge.Member(move.Group, "CurrentOrder");
                bool running = ReferenceEquals(current, move.Order);
                bool active = running || current == null
                    && ReferenceEquals(GameBridge.Member(move.Group, "FirstOrder"), move.Order);
                if (active && (now < move.Until || NetClock.Following && NetClock.HostSpeed <= 0f)) return true;
                // Once started, compare positions, not the distant destination with a
                // point along the route. A stationary host still gets the normal settle.
                float x, z;
                if (move.Accepted && running && now - heard.StableSince < SettleDelaySeconds
                    && ReadPosition(move.Group, out x, out z)
                    && !ShouldIssueMove(x, z, heard.X, heard.Z, true)) return true;
                // MoveOrder.Execute reapplies its old destination on the next tick.
                // End only that active instance before the authoritative MoveTo.
                if (active && NetOrders.WithdrawGroundOrder(move.Group, move.Order)) LastTarget.Remove(move.Id);
            }
            heard.Prediction = null;
            // The native queue may have started a Shift-queued order in the meantime.
            return heard.Queued.Count > 0 && HoldingMove(heard, now);
        }

        private static LocalMove StartedQueuedMove(FollowTarget heard, float now)
        {
            for (int i = 0; i < heard.Queued.Count; i++)
            {
                LocalMove queued = heard.Queued[i];
                if (queued.Owner != NetPatches.CurrentSeat || !NetCoop.OwnsSquad(queued.Owner, queued.Handle)
                    || !ReferenceEquals(ByHandle(queued.Handle), queued.Group)) continue;
                if (!ReferenceEquals(GameBridge.Member(queued.Group, "CurrentOrder"), queued.Order)) continue;
                heard.Queued.RemoveAt(i);
                queued.Waiting = false;
                queued.Started = now;
                queued.Until = now + (queued.Accepted ? SettleDelaySeconds : .5f);
                return queued;
            }
            return null;
        }

        private static object QueueOf(object group)
        {
            return GameBridge.Member(GameBridge.Member(group, "OrdersHandlers"), "OrdersQueue");
        }

        internal static void ResolveLocalMove(LocalMove move, bool accepted)
        {
            if (move == null || move.Owner != NetPatches.CurrentSeat || !NetCoop.OwnsSquad(move.Owner, move.Handle)
                || !ReferenceEquals(ByHostId(move.Id), move.Group)
                || !ReferenceEquals(ByHandle(move.Handle), move.Group)) return;
            FollowTarget heard;
            bool tracked = FollowTargets.TryGetValue(move.Id, out heard);
            bool latest = tracked && (ReferenceEquals(heard.Prediction, move) || heard.Queued.Contains(move));
            if (accepted)
            {
                move.Accepted = true;
                if (latest)
                {
                    move.Until = Math.Min(move.Until, UnityEngine.Time.unscaledTime + SettleDelaySeconds);
                    ScheduleSettle(move.Id, heard);
                }
                return;
            }
            if (tracked)
            {
                if (ReferenceEquals(heard.Prediction, move)) heard.Prediction = null;
                else heard.Queued.Remove(move);
            }
            if (NetOrders.WithdrawGroundOrder(move.Group, move.Order) && !move.Waiting && heard != null
                && heard.Prediction == null && heard.HasPosition)
                MoveMirror(move.Id, move.Group, heard);
        }

        public static void RememberTarget(int handle, float x, float z)
        {
            string id;
            if (!HandleIds.TryGetValue(handle, out id) || string.IsNullOrEmpty(id)) return;
            LastTarget[id] = new[] { x, z };
            FollowTarget heard;
            if (FollowTargets.TryGetValue(id, out heard)) ScheduleSettle(id, heard);
        }

        /// <summary>Our own copy of a group the host names by its stable group id.</summary>
        public static object ByHostId(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            object group;
            return Index.TryGetValue(id, out group) && GameBridge.Alive(group) ? group : null;
        }

        /// <summary>Our own copy of the group the host calls <paramref name="handle"/>.</summary>
        public static object ByHandle(int handle)
        {
            object group;
            return ByHandleMap.TryGetValue(handle, out group) && GameBridge.Alive(group) ? group : null;
        }

        /// <summary>
        /// The host's handle for one of our groups, or 0 when the group is not one we sync.
        /// The move hook needs this direction: the player clicks with a Group in hand, and
        /// the wire speaks handles.
        /// </summary>
        public static int HandleOf(object group)
        {
            if (group == null) return 0;
            foreach (KeyValuePair<int, object> kv in ByHandleMap)
                if (ReferenceEquals(kv.Value, group)) return kv.Key;
            return 0;
        }

        public static int HandleCount { get { return ByHandleMap.Count; } }

        /// <summary>
        /// Adopt a group we just created ourselves (a rebuilt wave) under the host's id,
        /// so the destination stream drives it instead of spawning a second copy.
        /// </summary>
        public static void Register(string hostId, object group)
        {
            if (string.IsNullOrEmpty(hostId) || !GameBridge.Alive(group)) return;
            object previous;
            if (Index.TryGetValue(hostId, out previous) && !ReferenceEquals(previous, group)) Forget(hostId, previous);
            Index[hostId] = group;
            NetVision.NoteGroup(hostId, group);
        }

        public static void Forget(string hostId)
        {
            if (string.IsNullOrEmpty(hostId)) return;
            object group;
            if (!Index.TryGetValue(hostId, out group)) return;
            Index.Remove(hostId); PendingGroups.Remove(hostId); LastTarget.Remove(hostId);
            if (_batchingMovement) Movements.Remove(hostId);
            FollowTargets.Remove(hostId); Unsettled.Remove(hostId);
            AppliedFastSequences.Remove(hostId);
            FastMovingGroups.Remove(hostId);
            var handles = new List<int>();
            foreach (var pair in ByHandleMap) if (ReferenceEquals(pair.Value, group)) handles.Add(pair.Key);
            foreach (int handle in handles) { ByHandleMap.Remove(handle); HandleIds.Remove(handle); }
            NetVision.ForgetGroup(group);
        }

        public static void Forget(string hostId, object group)
        {
            if (string.IsNullOrEmpty(hostId)) return;
            object current;
            if (group != null && Index.TryGetValue(hostId, out current) && !ReferenceEquals(current, group)) return;
            Index.Remove(hostId); LastTarget.Remove(hostId); PendingGroups.Remove(hostId);
            if (_batchingMovement) Movements.Remove(hostId);
            FollowTargets.Remove(hostId); Unsettled.Remove(hostId);
            AppliedFastSequences.Remove(hostId);
            FastMovingGroups.Remove(hostId);
            Dictionary<string, object> members;
            if (GroupCharacters.TryGetValue(hostId, out members))
            {
                foreach (string id in new List<string>(members.Keys)) RemoveCharacterAlias(members, id);
                GroupCharacters.Remove(hostId);
            }
            var handles = new List<int>();
            foreach (var handle in HandleIds) if (handle.Value == hostId) handles.Add(handle.Key);
            foreach (int handle in handles) { HandleIds.Remove(handle); ByHandleMap.Remove(handle); }
        }

        public static bool ShouldIssueMove(float lastX, float lastZ, float x, float z, bool hasLast)
        {
            if (!hasLast) return true;
            float dx = x - lastX;
            float dz = z - lastZ;
            return dx * dx + dz * dz >= RepathDistance * RepathDistance;
        }

        /// <summary>Create the same squad on this machine (a person we never had).</summary>
        private static object Spawn(GroupState state)
        {
            if (_build == null) return null;
            if (state.Members <= 0) return null;
            bool partial = HasPartialMembership(state);
            if (!string.IsNullOrEmpty(state.Owner) && (state.CharacterIds == null
                || (!partial && state.CharacterIds.Length != state.Members))) return null;
            try
            {
                object draft = null;
                if (!string.IsNullOrEmpty(state.Owner))
                {
                    Type configType = ReflectionUtil.FindType("Gameplay.Units.Player.SquadsConfig");
                    object config = configType == null ? null : NetTreasury.Config(configType);
                    draft = GameBridge.Member(config, "GroupDraft");
                }
                if (draft == null && !string.IsNullOrEmpty(state.Draft) && _getDraftByName != null)
                {
                    // Bind can run on the main menu, before the game's configs exist.
                    // Resolve again at the actual spawn boundary after the scene loads.
                    if (_groupsConfig == null && _configType != null)
                        _groupsConfig = ResolveConfig(_configType, "GroupsConfig");
                    if (_groupsConfig != null)
                        draft = _getDraftByName.Invoke(_groupsConfig, new object[] { state.Draft });
                }
                if (draft == null) return null;
                object builder = GameBridge.Resolve("Gameplay.Units.GroupBuilder");
                if (builder == null) return null;
                Type t = builder.GetType();
                Call(t, builder, "Clear");
                if (!string.IsNullOrEmpty(state.Owner) && state.CharacterIds != null && state.CharacterIds.Length > 0)
                {
                    Type characterType = NetUnits.CharacterType;
                    if (characterType == null) return null;
                    Array people = Array.CreateInstance(characterType, state.CharacterIds.Length);
                    for (int i = 0; i < state.CharacterIds.Length; i++)
                    {
                        object person = NetUnits.Find(state.CharacterIds[i]);
                        if (person == null) return null;
                        people.SetValue(person, i);
                    }
                    MethodInfo use = t.GetMethod("SetCharactersToUse", BindingFlags.Public | BindingFlags.Instance);
                    if (use == null) return null;
                    use.Invoke(builder, new object[] { people });
                }
                else
                {
                    int count = partial ? state.CharacterIds.Length : state.Members;
                    if (count <= 0) return null;
                    Call(t, builder, "SetCharactersCountToCreate", count);
                }
                Call(t, builder, "SetPosition", NewVector(state.X, 0f, state.Z));
                object group = _build.Invoke(builder, new[] { draft });
                if (group == null) return null;
                Call(group.GetType(), group, "UpdateViewRange", true);
                _spawned++;
                return group;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("group spawn: " + e.Message);
                return null;
            }
        }

        private static void Call(Type t, object target, string name, params object[] args)
        {
            try
            {
                MethodInfo m = GameBridge.Method(t, name, args == null ? 0 : args.Length);
                if (m != null) m.Invoke(target, args);
            }
            catch (Exception) { }
        }

        public static void RebuildIndex()
        {
            Index.Clear();
            if (!_bound) return;
            List<object> all = Gather();
            for (int i = 0; i < all.Count; i++)
            {
                object group = all[i];
                try
                {
                    string id = _id.GetValue(group, null) as string;
                    if (!string.IsNullOrEmpty(id)) Index[id] = group;
                }
                catch (Exception) { }
            }
        }

        // ---------------------------------------------------------------- shared

        private static bool ReadPosition(object group, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object transform = _transform.GetValue(group, null);
                object v = transform == null ? null : _position.GetValue(transform, null);
                if (v == null) return false;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static object NewVector(float x, float y, float z)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector3");
            return Activator.CreateInstance(vt, x, y, z);
        }

        private static object ResolveConfig(Type configType, string fieldName)
        {
            try
            {
                Type configs = ReflectionUtil.FindType("JutsuGamesConfig.Runtime.Configs")
                               ?? ReflectionUtil.FindType("Ifz.Configs")
                               ?? ReflectionUtil.FindType("Configs");
                if (configs == null) return null;
                foreach (MethodInfo m in configs.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "GetConfig" || !m.IsGenericMethodDefinition) continue;
                    if (m.GetGenericArguments().Length != 1 || m.GetParameters().Length != 0) continue;
                    object value = m.MakeGenericMethod(configType).Invoke(null, null);
                    if (value != null) return value;
                }
            }
            catch (Exception) { }
            return null;
        }

        public static string Line()
        {
            if (!_bound) return "";
            return "队伍 " + _driven + " 支"
                   + (_spawned > 0 ? "（新生成 " + _spawned + "）" : "")
                   + (_trimmed > 0 ? "（阵亡 " + _trimmed + "）" : "");
        }
    }
}
