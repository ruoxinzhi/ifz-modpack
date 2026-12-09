using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Host-side bridge to the living world. Every reflection path here was
    /// verified against the decompiled corpus or inherited from shipped layers:
    /// - Gameplay.Units.Enemy.GroupsController.Groups   -> every hostile group
    /// - Gameplay.Units.SquadsController.Squads          -> player squads
    /// - Controllers.HqController -> MainHq              -> the player HQ
    /// - Group.TargetHandler.SetTarget(t,temp,intr)      -> native order
    /// - Group.AffiliationProvider.Set(Fraction, Aff.)   -> the truce/backstab table
    ///
    /// The whole class degrades silently to "no world" outside a run: resolve
    /// failures return empty collections and null targets, so a link that
    /// outlives its map can never crash the game - it just goes idle.
    /// </summary>
    public static class NetHost
    {
        private static PropertyInfo _enemyGroups;      // GroupsController.Groups
        private static PropertyInfo _squadGroups;      // SquadsController.Squads
        private static PropertyInfo _groupFraction;    // Group.Fraction
        private static PropertyInfo _groupAffiliation; // Group.AffiliationProvider
        private static PropertyInfo _groupPosition;    // Group.Position (Vector3)
        private static PropertyInfo _groupCount;       // Group member count (int)
        private static PropertyInfo _groupTargetHandler;
        private static MethodInfo _setTarget;
        private static MethodInfo _affSetPair;         // AffiliationProvider.Set(Fraction, Affiliation)
        private static PropertyInfo _hqProperty2;
        private static MethodInfo _groupIsEmpty;

        private static readonly Dictionary<object, int> Handles =
            new Dictionary<object, int>();
        private static readonly Dictionary<int, object> ByHandle =
            new Dictionary<int, object>();
        private sealed class GroupRetirementListener
        {
            private readonly object _group;
            public GroupRetirementListener(object group) { _group = group; }
            public void Retired(object ignored) { ForgetGroup(_group); }
        }
        private sealed class GroupRetirementSubscription
        {
            public EventInfo Event;
            public Delegate Handler;
            public GroupRetirementListener Listener;
        }
        private static readonly Dictionary<object, GroupRetirementSubscription> RetirementSubscriptions =
            new Dictionary<object, GroupRetirementSubscription>(NetEconomy.ReferenceComparer.Instance);
        private sealed class PlayerSquadOwnership
        {
            public bool Dirty = true;
            public bool HasMemberEvents;
            public bool Mixed;
            public long SeenGeneration;
            public int PopulationRevision;
            public string Owner;
            public SquadOwnershipListener Listener;
            public readonly List<SquadOwnershipSubscription> Subscriptions =
                new List<SquadOwnershipSubscription>();
        }
        private sealed class SquadOwnershipSubscription
        {
            public EventInfo Event;
            public object Target;
            public Delegate Handler;
        }
        private sealed class SquadOwnershipListener
        {
            private readonly object _squad;
            public SquadOwnershipListener(object squad) { _squad = squad; }
            public void MembershipChanged(int count) { MarkPlayerSquadDirty(_squad); }
            public void CharactersSwapped() { MarkPlayerSquadDirty(_squad); }
        }
        private static readonly Dictionary<object, PlayerSquadOwnership> PlayerSquadOwners =
            new Dictionary<object, PlayerSquadOwnership>();
        private static readonly List<object> RetiredPlayerSquads = new List<object>();
        private static long _playerSquadGeneration;
        private static int _nextHandle = 1;

        public static bool Bound { get; private set; }

        /// <summary>Resolve every reflection handle. False = play solo.</summary>
        public static bool Bind()
        {
            Unbind();
            Type enemyGroups = ReflectionUtil.FindType("Gameplay.Units.Enemy.GroupsController");
            Type squads = ReflectionUtil.FindType("Gameplay.Units.SquadsController");
            Type group = ReflectionUtil.FindType("Gameplay.Units.Group");
            Type hq = ReflectionUtil.FindType("Controllers.HqController");
            if (enemyGroups == null || squads == null || group == null) return false;

            _enemyGroups = enemyGroups.GetProperty("Groups",
                BindingFlags.Public | BindingFlags.Instance);
            _squadGroups = squads.GetProperty("Squads",
                BindingFlags.Public | BindingFlags.Instance);
            _groupFraction = group.GetProperty("Fraction",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _groupAffiliation = group.GetProperty("AffiliationProvider",
                BindingFlags.Public | BindingFlags.Instance);
            _groupPosition = group.GetProperty("Position",
                BindingFlags.Public | BindingFlags.Instance);
            _groupTargetHandler = group.GetProperty("TargetHandler",
                BindingFlags.Public | BindingFlags.Instance);
            _groupCount = group.GetProperty("MembersCount",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? group.GetProperty("Count",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _groupIsEmpty = group.GetMethod("IsEmpty", BindingFlags.Public | BindingFlags.Instance);
            _hqProperty2 = hq == null ? null : hq.GetProperty("MainHq",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?? hq.GetProperty("MainHeadquarter",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            Type providerType = ReflectionUtil.FindType("Gameplay.Units.AffiliationProvider");
            if (providerType == null) return false;
            _affSetPair = FindSetPair(providerType);
            if (!NetPact.Bind()) return false;

            Type handler = ReflectionUtil.FindType("Gameplay.Units.Enemy.TargetHandler");
            _setTarget = handler == null ? null : handler.GetMethod("SetTarget",
                BindingFlags.Public | BindingFlags.Instance);

            Bound = _enemyGroups != null && _squadGroups != null && _groupPosition != null
                    && _setTarget != null && _groupTargetHandler != null;
            return Bound;
        }

        public static void Unbind()
        {
            Bound = false;
            _enemyGroups = _squadGroups = _groupFraction = _groupPosition = null;
            _groupTargetHandler = _groupCount = _hqProperty2 = null;
            _setTarget = _affSetPair = null;
            _groupIsEmpty = null;
            ClearPlayerSquadOwners();
            ClearGroupRetirementSubscriptions();
            Handles.Clear();
            ByHandle.Clear();
            _nextHandle = 1;
        }

        // ---------------------------------------------------------- groups

        /// <summary>Stable handle for a live group; the client addresses groups by it.</summary>
        public static int HandleOf(object group)
        {
            int handle;
            if (Handles.TryGetValue(group, out handle)) return handle;
            handle = _nextHandle++;
            Handles[group] = handle;
            ByHandle[handle] = group;
            WatchGroupRetirement(group);
            return handle;
        }

        private static void WatchGroupRetirement(object group)
        {
            if (group == null || RetirementSubscriptions.ContainsKey(group)) return;
            try
            {
                EventInfo notification = group.GetType().GetEvent("OnEmpty",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo callback = typeof(GroupRetirementListener).GetMethod("Retired", BindingFlags.Public | BindingFlags.Instance);
                if (notification == null || notification.EventHandlerType == null || callback == null) return;
                var listener = new GroupRetirementListener(group);
                Delegate handler = Delegate.CreateDelegate(notification.EventHandlerType, listener, callback, false);
                if (handler == null) return;
                notification.AddEventHandler(group, handler);
                RetirementSubscriptions.Add(group, new GroupRetirementSubscription
                { Event = notification, Handler = handler, Listener = listener });
            }
            catch (Exception e) { ModPackLog.VerboseInfo("group retirement hook skipped: " + e.Message); }
        }

        private static void ClearGroupRetirementSubscriptions()
        {
            foreach (KeyValuePair<object, GroupRetirementSubscription> pair in RetirementSubscriptions)
                try { pair.Value.Event.RemoveEventHandler(pair.Key, pair.Value.Handler); }
                catch (Exception) { }
            RetirementSubscriptions.Clear();
        }

        public static void ForgetGroup(object group)
        {
            if (group == null) return;
            GroupRetirementSubscription subscription;
            if (RetirementSubscriptions.TryGetValue(group, out subscription))
            {
                RetirementSubscriptions.Remove(group);
                try { subscription.Event.RemoveEventHandler(group, subscription.Handler); }
                catch (Exception) { }
            }
            PlayerSquadOwnership ownerWatch;
            if (PlayerSquadOwners.TryGetValue(group, out ownerWatch))
            {
                UnsubscribePlayerSquad(ownerWatch);
                PlayerSquadOwners.Remove(group);
            }
            int handle;
            if (!Handles.TryGetValue(group, out handle)) return;
            Handles.Remove(group);
            object current;
            if (ByHandle.TryGetValue(handle, out current) && ReferenceEquals(current, group)) ByHandle.Remove(handle);
            NetCoop.ForgetSquad(handle);
            NetGroups.ForgetNativeGroup(group);
            NetVision.ForgetGroup(group);
        }

        public static object GroupByHandle(int handle)
        {
            object group;
            return ByHandle.TryGetValue(handle, out group) ? group : null;
        }

        /// <summary>
        /// Look up a handle without minting one. Combat asks this for every group it
        /// considers, so it must not grow the table as a side effect.
        /// </summary>
        public static bool TryHandleOf(object group, out int handle)
        {
            handle = 0;
            if (group == null) return false;
            return Handles.TryGetValue(group, out handle);
        }

        /// <summary>Player squads (kind 0) + hostile groups (kind 1/2) as wire samples.</summary>
        public static List<UnitSample> CollectUnits()
        {
            List<UnitSample> list = new List<UnitSample>();
            if (!Bound) return list;
            AppendSquads(list);
            AppendEnemies(list);
            return list;
        }

        private static void AppendSquads(List<UnitSample> list)
        {
            AttributePlayerSquads();
            object controller = GameBridge.Resolve("Gameplay.Units.SquadsController");
            object squads = controller == null || _squadGroups == null
                ? null : _squadGroups.GetValue(controller, null);
            AppendList(squads, 0, list);
        }

        public static void AttributePlayerSquads()
        {
            object controller = GameBridge.Resolve("Gameplay.Units.SquadsController");
            PropertyInfo property = controller == null ? null : _squadGroups
                ?? controller.GetType().GetProperty("Squads");
            IEnumerable squads = property == null ? null : property.GetValue(controller, null) as IEnumerable;
            if (squads == null) { ClearPlayerSquadOwners(); return; }
            long generation = unchecked(++_playerSquadGeneration);
            int populationRevision = NetPopulation.OwnershipRevision;
            foreach (object squad in squads)
            {
                if (squad == null) continue;
                PlayerSquadOwnership cached;
                if (!PlayerSquadOwners.TryGetValue(squad, out cached))
                {
                    cached = TrackPlayerSquad(squad);
                    PlayerSquadOwners.Add(squad, cached);
                }
                cached.SeenGeneration = generation;
                int handle = HandleOf(squad);
                string current = NetCoop.OwnerOfSquad(handle);
                if (cached.PopulationRevision != populationRevision) cached.Dirty = true;
                // Older bindings without native membership events keep the exact scan path.
                if (!cached.HasMemberEvents) cached.Dirty = true;
                if (cached.Dirty)
                {
                    string owner = null; bool mixed = false;
                    IEnumerable people = GameBridge.Member(squad, "Characters") as IEnumerable;
                    if (people != null)
                        foreach (object person in people)
                        {
                            string known = NetPopulation.AttributedOwner(person);
                            if (known == null) continue;
                            if (owner != null && owner != known) { mixed = true; break; }
                            owner = known;
                        }
                    cached.Owner = owner;
                    cached.Mixed = mixed;
                    cached.Dirty = false;
                    cached.PopulationRevision = populationRevision;
                }
                if (cached.Mixed) continue;
                // Native load order can reuse another squad's previous wire handle.
                // The persisted character identity takes precedence over that handle.
                string resolved = cached.Owner ?? current ?? NetBases.HostSeat ?? "p0";
                if (resolved != current) NetCoop.BindSquad(handle, resolved);
            }
            RetiredPlayerSquads.Clear();
            foreach (KeyValuePair<object, PlayerSquadOwnership> entry in PlayerSquadOwners)
                if (entry.Value.SeenGeneration != generation) RetiredPlayerSquads.Add(entry.Key);
            for (int i = 0; i < RetiredPlayerSquads.Count; i++)
            {
                object squad = RetiredPlayerSquads[i];
                PlayerSquadOwnership cached = PlayerSquadOwners[squad];
                UnsubscribePlayerSquad(cached);
                PlayerSquadOwners.Remove(squad);
            }
        }

        private static PlayerSquadOwnership TrackPlayerSquad(object squad)
        {
            var cached = new PlayerSquadOwnership { Listener = new SquadOwnershipListener(squad) };
            SubscribePlayerSquadEvent(squad, cached, "CharactersNumberChanged", "MembershipChanged");
            SubscribePlayerSquadEvent(squad, cached, "OnCharactersSwaped", "CharactersSwapped");
            cached.HasMemberEvents = cached.Subscriptions.Exists(s => s.Event.Name == "CharactersNumberChanged");
            return cached;
        }

        private static void SubscribePlayerSquadEvent(object squad, PlayerSquadOwnership cached,
            string eventName, string callbackName)
        {
            try
            {
                EventInfo eventInfo = squad.GetType().GetEvent(eventName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo callback = cached.Listener.GetType().GetMethod(callbackName,
                    BindingFlags.Public | BindingFlags.Instance);
                if (eventInfo == null || callback == null || eventInfo.EventHandlerType == null) return;
                Delegate handler = Delegate.CreateDelegate(eventInfo.EventHandlerType, cached.Listener, callback, false);
                if (handler == null) return;
                eventInfo.AddEventHandler(squad, handler);
                cached.Subscriptions.Add(new SquadOwnershipSubscription
                { Event = eventInfo, Target = squad, Handler = handler });
            }
            catch (Exception) { }
        }

        private static void MarkPlayerSquadDirty(object squad)
        {
            PlayerSquadOwnership cached;
            if (squad != null && PlayerSquadOwners.TryGetValue(squad, out cached)) cached.Dirty = true;
        }

        private static void UnsubscribePlayerSquad(PlayerSquadOwnership cached)
        {
            for (int i = 0; i < cached.Subscriptions.Count; i++)
            {
                SquadOwnershipSubscription subscription = cached.Subscriptions[i];
                try { subscription.Event.RemoveEventHandler(subscription.Target, subscription.Handler); }
                catch (Exception) { }
            }
            cached.Subscriptions.Clear();
        }

        private static void ClearPlayerSquadOwners()
        {
            foreach (PlayerSquadOwnership cached in PlayerSquadOwners.Values) UnsubscribePlayerSquad(cached);
            PlayerSquadOwners.Clear();
            RetiredPlayerSquads.Clear();
        }

        private static void AppendEnemies(List<UnitSample> list)
        {
            object controller = GameBridge.Resolve("Gameplay.Units.Enemy.GroupsController");
            object groups = controller == null || _enemyGroups == null
                ? null : _enemyGroups.GetValue(controller, null);
            AppendList(groups, 1, list);
        }

        private static void AppendList(object enumerable, byte kind, List<UnitSample> list)
        {
            if (enumerable == null) return;
            System.Collections.IEnumerable e = enumerable as System.Collections.IEnumerable;
            if (e == null) return;
            foreach (object group in e)
            {
                if (group == null || IsEmpty(group)) continue;
                float x, z;
                if (!TryPosition(group, out x, out z)) continue;
                list.Add(new UnitSample
                {
                    Id = HandleOf(group),
                    Kind = kind,
                    X = x,
                    Z = z,
                    Count = MemberCount(group)
                });
            }
        }

        /// <summary>The two-enum Set(Fraction, Affiliation) overload on the provider.</summary>
        private static MethodInfo FindSetPair(Type provider)
        {
            foreach (MethodInfo m in provider.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "Set" && ps.Length == 2 && ps[0].ParameterType.IsEnum
                    && ps[1].ParameterType.IsEnum)
                    return m;
            }
            return null;
        }

        private static bool IsEmpty(object group)
        {
            try { return _groupIsEmpty != null && (bool)_groupIsEmpty.Invoke(group, null); }
            catch (Exception) { return false; }
        }

        private static bool TryPosition(object group, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object v = _groupPosition.GetValue(group, null);
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static byte MemberCount(object group)
        {
            try
            {
                if (_groupCount == null) return 1;
                object v = _groupCount.GetValue(group, null);
                return v == null ? (byte)1 : (byte)Convert.ToInt32(v);
            }
            catch (Exception) { return 1; }
        }

        // ---------------------------------------------------------- orders

        /// <summary>Native targeting through Group.TargetHandler.SetTarget.</summary>
        public static void OrderTarget(object group, object target, bool temporary, bool interruptable)
        {
            object handler = _groupTargetHandler.GetValue(group, null);
            if (handler == null) throw new InvalidOperationException("group has no targeting");
            _setTarget.Invoke(handler, new[] { target, (object)temporary, interruptable });
        }

        public static void ClearTarget(object group)
        {
            object handler = _groupTargetHandler.GetValue(group, null);
            if (handler == null) return;
            MethodInfo clear = handler.GetType().GetMethod("ClearTarget",
                BindingFlags.Public | BindingFlags.Instance);
            if (clear != null) clear.Invoke(handler, null);
        }

        /// <summary>Group.MoveTo(Vector3) - official walking order (Group.cs:2887).</summary>
        public static void OrderMoveGroup(object group, float x, float z)
        {
            NetWorld.MoveGroup(group, x, z);
        }

        /// <summary>The live player HQ, or null outside a run.</summary>
        public static object PlayerHq()
        {
            try
            {
                if (_hqProperty2 == null)
                {
                    Type type = ReflectionUtil.FindType("Controllers.HqController");
                    if (type == null) return null;
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
                        | BindingFlags.Static | BindingFlags.Instance;
                    _hqProperty2 = type.GetProperty("MainHeadquarter", flags)
                        ?? type.GetProperty("MainHq", flags);
                }
                if (_hqProperty2 == null) return null;
                MethodInfo getter = _hqProperty2.GetGetMethod(true);
                if (getter == null) return null;
                object controller = getter.IsStatic ? null
                    : GameBridge.Resolve(_hqProperty2.DeclaringType.FullName);
                if (!getter.IsStatic && controller == null) return null;
                return _hqProperty2.GetValue(controller, null);
            }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------ pact

        /// <summary>
        /// Apply the truce/backstab switch to both affiliation tables. Enum
        /// values travel as objects so the same code runs under net472 enums.
        /// </summary>
        public static void ApplyPact(bool truce)
        {
            if (!Bound || _affSetPair == null || _groupFraction == null || _groupAffiliation == null)
                return;
            Type fractionEnum = _groupFraction.PropertyType;
            Type affiliationEnum = null;
            object bandits = Enum.Parse(fractionEnum, NetPact.CommandedFractionName);
            object player = Enum.Parse(fractionEnum, "Player");
            // the affiliation enum rides on the provider's Set signature
            ParameterInfo[] ps = _affSetPair.GetParameters();
            if (ps.Length == 2) affiliationEnum = ps[1].ParameterType;
            if (affiliationEnum == null) return;
            object hostile = Enum.Parse(affiliationEnum, truce ? "Neutral" : "Hostile");

            SetTable(player, bandits, hostile);     // what player groups think of Bandits
            SetTable(bandits, player, hostile);     // what commanded groups think of Player
        }

        private static void SetTable(object whoFraction, object aboutFraction, object affiliation)
        {
            ApplyToSide("Gameplay.Units.SquadsController", _squadGroups, whoFraction,
                aboutFraction, affiliation);
            ApplyToSide("Gameplay.Units.Enemy.GroupsController", _enemyGroups, whoFraction,
                aboutFraction, affiliation);
        }

        private static void ApplyToSide(string controllerType, PropertyInfo listProp,
            object whoFraction, object aboutFraction, object affiliation)
        {
            object controller = GameBridge.Resolve(controllerType);
            object list = controller == null || listProp == null
                ? null : listProp.GetValue(controller, null);
            if (list == null) return;
            System.Collections.IEnumerable e = list as System.Collections.IEnumerable;
            if (e == null) return;
            foreach (object group in e)
            {
                if (group == null) continue;
                try
                {
                    object fraction = _groupFraction.GetValue(group, null);
                    if (!Equals(fraction, whoFraction)) continue;
                    object provider = _groupAffiliation.GetValue(group, null);
                    if (provider == null) continue;
                    _affSetPair.Invoke(provider, new[] { aboutFraction, affiliation });
                }
                catch (Exception ex)
                {
                    ModPackLog.Warn("pact table skip: " + ex.Message);
                }
            }
        }
    }
}
