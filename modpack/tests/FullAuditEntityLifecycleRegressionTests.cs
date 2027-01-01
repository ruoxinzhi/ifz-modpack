using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditEntityLifecycleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    public sealed class Person : Gameplay.Units.Characters.Character
    {
        public Group NativeGroup;
        public int Deaths;
        private Vector3 _position;
        public int PositionWrites;
        public Vector3 Position
        {
            get { return _position; }
            set { _position = value; PositionWrites++; }
        }
        public void Kill(Gameplay.Units.SubtractionHpReason reason)
        { Deaths++; Health.Kill(reason); if (NativeGroup != null) NativeGroup.Remove(this); }
        public void AssignGroup(Group group, bool silent, int indexToAssign = -1)
        {
            if (NativeGroup != null) NativeGroup.People.Remove(this);
            NativeGroup = group;
            if (group != null) group.People.Add(this);
        }
    }
    public sealed class Group : Gameplay.Units.Group
    {
        public readonly List<Person> People = new List<Person>();
        public int EmptyEvents;
        public bool FailRetirementOnce;
        public IReadOnlyList<Person> Characters { get { return People; } }
        public void KillAllCharacters(Gameplay.Units.SubtractionHpReason reason)
        {
            if (FailRetirementOnce) { FailRetirementOnce = false; throw new InvalidOperationException("native retirement failed"); }
            foreach (Person person in People.ToArray()) person.Kill(reason);
        }
        public Person Add(string id)
        { var person = new Person { Id = id, NativeGroup = this }; People.Add(person); return person; }
        public void Remove(Person person)
        { People.Remove(person); if (People.Count == 0) EmptyEvents++; }
    }
    public sealed class Builder
    {
        private int _members;
        private Vector3 _position;
        public readonly List<Group> Created = new List<Group>();
        public void Clear() { _members = 0; }
        public void SetCharactersCountToCreate(int count) { _members = count; }
        public void SetPosition(Vector3 position) { _position = position; }
        public Group Build(object draft)
        {
            var group = new Group { Id = "audit-built-" + Created.Count, Type = "inf_human" };
            group.transform.position = _position;
            for (int i = 0; i < _members; i++) group.Add(group.Id + "-person-" + i);
            Created.Add(group); return group;
        }
    }
    public sealed class ThrowingSwarm : Gameplay.Units.Swarms.Swarm
    {
        public bool FailNextPhysical = true;
        public new void Add(Gameplay.Units.Group group)
        {
            base.Add(group);
            if (FailNextPhysical) { FailNextPhysical = false; throw new InvalidOperationException("native add failed after attachment"); }
        }
    }
    public sealed class ThrowingSwarmFactory
    {
        public readonly List<ThrowingSwarm> Created = new List<ThrowingSwarm>();
        public ThrowingSwarm Create(string id)
        { var swarm = new ThrowingSwarm { Id = id }; Created.Add(swarm); return swarm; }
    }
    private static void GroupBatch(Action run, bool apply = true)
    {
        NetGroups.BeginMovementBatch();
        try { run(); }
        finally { NetGroups.EndMovementBatch(apply); }
    }

    private static void UnitBatch(Action run, bool apply = true)
    {
        NetUnits.BeginMovementBatch();
        try { run(); }
        finally { NetUnits.EndMovementBatch(apply); }
    }

    private static void CheckMovementBursts(Action<string, bool, string> check)
    {
        var local = new Group { Id = "audit-motion", Type = "inf_human" };
        local.Add("audit-motion-person");
        NetGroups.Register(local.Id, local);
        Action<uint, float> group = (seq, x) => NetHorde.ApplyPhysicalGroupsWithOrder(
            NetCmd.EncGroups(new List<GroupState> { new GroupState
            { Id = local.Id, Draft = local.Type, Members = 1, X = x } }).Payload, seq, 1UL, 0U);
        GroupBatch(() => {
            for (uint i = 1; i <= 12U; i++) group(i, 5f * i);
            group(8U, 90f);
        });
        check("Movement burst: one native path to the newest group sample after a client stall",
            local.MoveCount == 1 && local.LastMoveTarget.x == 60f,
            "paths=" + local.MoveCount + " target=" + local.LastMoveTarget.x);
        GroupBatch(() => group(13U, 80f), false);
        Time.unscaledTime += 1f; NetGroups.ApplyPending();
        check("Movement burst: cancelled paths never reappear on the settle timer",
            local.LastMoveTarget.x == 60f, "target=" + local.LastMoveTarget.x);
        int before = local.MoveCount;
        GroupBatch(() => {
            group(14U, 85f);
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = local.Id, Members = 0, FastWatermark = 13U } });
        });
        check("Movement burst: a reliable retirement cancels a staged fast path",
            local.MoveCount == before && local.People.Count == 0 && NetGroups.ByHostId(local.Id) == null,
            "paths=" + local.MoveCount + " people=" + local.People.Count);

        const int handle = 41123;
        var squad = new Group { Id = "audit-motion-squad", Type = "inf_human" };
        Person member = squad.Add("audit-motion-squad-member");
        var index = (IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null);
        index[member.Id] = member;
        NetGroups.Register(squad.Id, squad);
        Action<uint, float> own = (seq, x) => NetGroups.Apply(new List<GroupState> { new GroupState
            { Id = squad.Id, Handle = handle, Owner = "p1", FastSequence = seq, Members = 1,
                CharacterIds = new[] { member.Id }, X = x } });
        try
        {
            GroupBatch(() => { own(1U, 55f); NetCoop.NoteSquadOwner(handle, "p2"); });
            check("Movement burst: a staged path cannot outlive its owner's handle", squad.MoveCount == 0,
                "paths=" + squad.MoveCount);
            own(2U, 60f);
            GroupBatch(() => { own(3U, 72f); own(4U, 62f); });
            Time.unscaledTime += .18f; NetGroups.ApplyPending();
            bool held = squad.MoveCount == 1 && squad.LastMoveTarget.x == 60f;
            Time.unscaledTime += .15f; NetGroups.ApplyPending();
            check("Movement burst: skip an obsolete detour and settle the small final offset on time",
                held && squad.MoveCount == 2 && squad.LastMoveTarget.x == 62f,
                "held=" + held + " paths=" + squad.MoveCount + " x=" + squad.LastMoveTarget.x);
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 256; i++) NetGroups.IndexHandle(handle, squad.Id, squad);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            check("Movement burst: reindexing an unchanged handle does not allocate a temporary list",
                allocated == 0, "bytes=" + allocated);
            NetGroups.RememberTarget(handle, 120f, 0f);
            NetGroups.ApplyPending();
            check("Movement burst: changing a local target wakes a previously settled group",
                squad.MoveCount == 3 && squad.LastMoveTarget.x == 62f,
                "paths=" + squad.MoveCount + " x=" + squad.LastMoveTarget.x);
        }
        finally { NetCoop.ForgetSquad(handle); index.Remove(member.Id); }

        var resident = new Person { Id = "audit-motion-resident", Position = new Vector3(1f, 7f, 0f) };
        index[resident.Id] = resident;
        resident.PositionWrites = 0;
        Action<uint, float> unit = (seq, x) => NetUnits.Apply(new List<UnitState>
            { new UnitState { Id = resident.Id, FastSequence = seq, X = x, Z = -x } });
        UnitBatch(() => {
            for (uint i = 1; i <= 12U; i++) unit(i, i);
            unit(3U, 37f);
        });
        check("Movement burst: write the latest resident sample once and preserve the native elevation",
            resident.PositionWrites == 1 && resident.Position.x == 12f && resident.Position.y == 7f && resident.Position.z == -12f,
            "writes=" + resident.PositionWrites + " x=" + resident.Position.x);
        UnitBatch(() => unit(13U, 88f), false);
        NetUnits.ApplyPending();
        check("Movement burst: an aborted receive cannot replay a resident position",
            resident.Position.x == 12f, "x=" + resident.Position.x);
        UnitBatch(() => {
            unit(14U, 90f);
            NetUnits.Apply(new List<UnitState> { new UnitState { Id = resident.Id, FastWatermark = 14U, X = 23f } });
        });
        check("Movement burst: a reliable correction wins even at the same watermark",
            resident.Position.x == 23f, "x=" + resident.Position.x);
        UnitBatch(() => {
            unit(15U, 94f);
            index[resident.Id] = new Person { Id = resident.Id };
        });
        check("Movement burst: a replaced resident and its predecessor both reject the old job",
            resident.Position.x == 23f && ((Person)index[resident.Id]).PositionWrites == 0,
            "x=" + resident.Position.x);
        index.Remove(resident.Id);
        NetGroups.Reset(); NetHorde.Reset(); Time.unscaledTime = 100f;
        NetHorde.ApplyPending();
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; i++) NetHorde.ApplyPending();
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        check("Idle horde: empty retry queues allocate nothing on repeated render pumps", bytes == 0, "bytes=" + bytes);
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        Action<Type, string, object> set = (type, name, value) => {
            FieldInfo field = type.GetField(name, Hidden);
            if (!saved.ContainsKey(field)) saved[field] = field.GetValue(null);
            field.SetValue(null, value);
        };
        UnityEngine.Object[] originalScenes;
        Resources.All.TryGetValue(typeof(Zenject.SceneContext), out originalScenes);
        Func<UnitState, object> originalSpawn = NetUnits.Spawn;
        float originalTime = UnityEngine.Time.unscaledTime;
        try
        {
            NetGroups.Reset(); NetUnits.Unbind(); NetCombat.Reset();
            set(typeof(NetGroups), "_bound", true);
            set(typeof(NetGroups), "_id", typeof(Group).GetProperty("Id"));
            set(typeof(NetGroups), "_type", typeof(Group).GetProperty("Type"));
            set(typeof(NetGroups), "_characters", typeof(Group).GetProperty("Characters"));
            set(typeof(NetGroups), "_moveTo", typeof(Group).GetMethod("MoveTo"));
            set(typeof(NetGroups), "_characterKill", typeof(Person).GetMethod("Kill"));
            set(typeof(NetGroups), "_killAll", typeof(Group).GetMethod("KillAllCharacters"));
            set(typeof(NetGroups), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            set(typeof(NetGroups), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            set(typeof(NetUnits), "_bound", true);
            set(typeof(NetUnits), "_characterType", typeof(Person));
            set(typeof(NetUnits), "_id", typeof(Person).GetProperty("Id"));
            set(typeof(NetUnits), "_position", typeof(Person).GetProperty("Position"));
            set(typeof(NetUnits), "_transform", null);
            set(typeof(NetUnits), "_citizens", null); set(typeof(NetUnits), "_workers", null);
            set(typeof(NetUnits), "_groupType", typeof(Group));
            set(typeof(NetUnits), "_groupCharacters", typeof(Group).GetProperty("Characters"));
            NetCombat.Bind();
            var scene = new Zenject.SceneContext();
            var squads = new Gameplay.Units.SquadsController();
            scene.Container.Values[squads.GetType()] = squads;
            var builder = new Builder();
            var drafts = new InfectedRegressionTests.Drafts();
            set(typeof(NetGroups), "_build", typeof(Builder).GetMethod("Build"));
            set(typeof(NetGroups), "_groupsConfig", drafts);
            set(typeof(NetGroups), "_getDraftByName", typeof(InfectedRegressionTests.Drafts).GetMethod("GetDraftByName"));
            Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache(); UnityEngine.Time.unscaledTime = 100f;
            CheckMovementBursts(check);

            // A fast frame may arrive while the local group builder is temporarily
            // unavailable. A following reliable frame can carry an older watermark;
            // it must not replace the newer frame that is waiting for a retry.
            var waitingFast = new GroupState
            {
                Id = "audit-ordering-pending", Draft = "inf_human", Members = 1,
                X = 20f, FastSequence = 20U
            };
            NetGroups.Apply(new List<GroupState> { waitingFast });
            scene.Container.Values[typeof(Gameplay.Units.GroupBuilder)] = builder;
            GameBridge.ClearResolveCache();
            var olderReliable = new GroupState
            {
                Id = waitingFast.Id, Draft = waitingFast.Draft, Members = waitingFast.Members,
                X = 2f, FastWatermark = 19U
            };
            var accepted = new List<GroupState>();
            NetGroups.Apply(new List<GroupState> { olderReliable }, accepted);
            check("Group ordering: an older reliable frame cannot replace a pending newer fast frame",
                accepted.Count == 0 && NetGroups.ByHostId(waitingFast.Id) == null,
                "accepted=" + accepted.Count + " spawned=" + (NetGroups.ByHostId(waitingFast.Id) != null));
            NetGroups.ApplyPending();
            Group settledOrdering = NetGroups.ByHostId(waitingFast.Id) as Group;
            check("Group ordering: the pending fast frame is eventually applied after spawn recovers",
                settledOrdering != null && Math.Abs(settledOrdering.transform.position.x - 20f) < .01f,
                "x=" + (settledOrdering == null ? float.NaN : settledOrdering.transform.position.x));

            var savedPeers = NetPeerRegistry.Snapshot();
            try
            {
                NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "owner-test-h");
                var prior = NetPeerRegistry.Snapshot();
                string joining = NetPeerRegistry.Join("new", "owner-test-p").Owner;
                var full = NetPeerRegistry.Snapshot();
                var arriving = new GroupState { Id = "new-seat-squad", Members = 1, Draft = "inf_human", Owner = joining };
                var npc = new GroupState { Id = "no-seat-group", Members = 1, Draft = "inf_human" };
                byte[] plain = NetCmd.EncGroups(new List<GroupState> { arriving, npc }).Payload;
                arriving.Name = "新玩家的小队";
                byte[] named = NetCmd.EncGroups(new List<GroupState> { arriving }).Payload;
                NetPeerRegistry.ApplyRoster(prior);
                NetHorde.ApplyPhysicalGroupsWithOrder(plain, 24U, 1UL, 0U);
                bool noError = true;
                try { NetHorde.ApplyPhysicalGroupsWithOrder(named, 25U, 2UL, 0U); }
                catch (InvalidOperationException) { noError = false; }
                check("Group ordering: a fast frame ahead of its roster cannot create an NPC for another player or reject a valid name",
                    noError && NetGroups.ByHostId(arriving.Id) == null && NetGroups.ByHostId(npc.Id) != null,
                    "named=" + noError + " misclassified=" + (NetGroups.ByHostId(arriving.Id) != null));
                NetPeerRegistry.ApplyRoster(full);
                NetGroups.Apply(NetCmd.DecGroups(named), accepted);
                check("Group ordering: the reliable definition after the roster still establishes the correct squad",
                    accepted.Count == 1 && accepted[0].Owner == joining && accepted[0].Name == arriving.Name,
                    "accepted=" + accepted.Count);
            }
            finally { NetPeerRegistry.ApplyRoster(savedPeers); }

            var host = new Group { Id = "audit-enemy-host", Type = "inf_human" };
            host.Add("host-enemy-1").Health.SetHp(30f); host.Add("host-enemy-2"); squads.StubSquads.Add(host);
            List<GroupState> snapshot = NetGroups.Collect();
            List<CombatState> hostWounds = NetCmd.DecCombat(NetCmd.EncCombat(NetCombat.Collect()).Payload);
            check("Entity identity: native unowned groups transmit individual identities through the real wire",
                snapshot.Count == 1 && NetCmd.DecGroups(NetCmd.EncGroups(snapshot).Payload)[0].CharacterIds.Length == 2,
                "groups=" + snapshot.Count + " identities=" + (snapshot.Count == 0 ? -1 : snapshot[0].CharacterIds.Length));
            squads.StubSquads.Clear();
            List<GroupState> gone = NetGroups.Collect();
            check("Entity retirement: removing the last native group sends one zero-member state instead of only clearing the cache",
                gone.Count == 1 && gone[0].Id == host.Id && gone[0].Members == 0 && NetGroups.Collect().Count == 0,
                "retirements=" + gone.Count);

            var local = new Group { Id = "random-local-enemy", Type = "inf_human" };
            Person first = local.Add("local-enemy-1"), second = local.Add("local-enemy-2");
            NetGroups.Register(host.Id, local);
            var state = new GroupState { Id = host.Id, Draft = "inf_human", Handle = 190061, Members = 2,
                CharacterIds = new[] { "host-enemy-1", "host-enemy-2" } };
            NetGroups.Apply(NetCmd.DecGroups(NetCmd.EncGroups(new List<GroupState> { state }).Payload));
            hostWounds.RemoveAll(wound => wound.Id != "host-enemy-1");
            int wounds = NetCombat.Apply(hostWounds);
            check("Entity combat: host infected wounds reach the corresponding native guest body with a different local ID",
                wounds == 1 && Math.Abs(first.Health.Hp - 30f) < .4f && second.Health.Hp == 100f,
                "wounds=" + wounds + " firstHp=" + first.Health.Hp + " secondHp=" + second.Health.Hp);
            check("Entity identity: an NPC mapping preserves native local identities and resolves the host combat identity",
                first.Id == "local-enemy-1" && ReferenceEquals(NetUnits.Find("host-enemy-1"), first),
                "nativeId=" + first.Id);
            state.Members = 1; state.CharacterIds = new[] { "host-enemy-2" };
            NetGroups.Apply(new List<GroupState> { state });
            check("Entity survivors: an omitted host member dies while the identified survivor keeps its native body and health",
                first.Health.Hp == 0f && second.Health.Hp == 100f && local.People.Count == 1 && ReferenceEquals(local.People[0], second),
                "firstHp=" + first.Health.Hp + " secondHp=" + second.Health.Hp + " members=" + local.People.Count);

            var partialNpc = new Group { Id = "audit-partial-npc", Type = "inf_human" };
            Person partialNpcVisible = partialNpc.Add("local-partial-npc-visible");
            Person partialNpcHidden = partialNpc.Add("local-partial-npc-hidden");
            NetGroups.Register(partialNpc.Id, partialNpc);
            NetGroups.Apply(new List<GroupState> { new GroupState
            {
                Id = partialNpc.Id, Draft = "inf_human", Members = 3,
                CharacterIds = new[] { "host-partial-npc-visible" }
            } });
            IDictionary unitIndex = (IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null);
            var partialOwned = new Group { Id = "audit-partial-owned" };
            Person partialOwnedVisible = partialOwned.Add("host-partial-owned-visible");
            Person partialOwnedHidden = partialOwned.Add("host-partial-owned-hidden");
            unitIndex[partialOwnedVisible.Id] = partialOwnedVisible;
            unitIndex[partialOwnedHidden.Id] = partialOwnedHidden;
            NetGroups.Register(partialOwned.Id, partialOwned);
            NetGroups.Apply(new List<GroupState> { new GroupState
            {
                Id = partialOwned.Id, Owner = "p1", Members = 2,
                CharacterIds = new[] { partialOwnedVisible.Id }
            } });
            NetGroups.Apply(new List<GroupState> { new GroupState
            {
                Id = "audit-partial-spawn", Draft = "inf_human", Members = 3,
                CharacterIds = new[] { "host-partial-spawn-visible" }
            } });
            Group partialSpawned = NetGroups.ByHostId("audit-partial-spawn") as Group;
            IDictionary pendingGroups = (IDictionary)typeof(NetGroups).GetField("PendingGroups", Hidden).GetValue(null);
            bool partialPending = pendingGroups.Contains(partialNpc.Id)
                || pendingGroups.Contains(partialOwned.Id) || pendingGroups.Contains("audit-partial-spawn");
            check("Partial squad view: omitted fog-hidden members remain alive and do not block visible membership",
                !partialPending && partialNpc.People.Count == 2
                    && ReferenceEquals(NetUnits.Find("host-partial-npc-visible"), partialNpcVisible)
                    && partialNpcVisible.Deaths == 0 && partialNpcHidden.Deaths == 0
                    && partialOwned.People.Count == 2
                    && partialOwned.People.Contains(partialOwnedVisible)
                    && partialOwned.People.Contains(partialOwnedHidden),
                "partialPending=" + partialPending + " pendingCount=" + pendingGroups.Count
                    + " npc=" + partialNpc.People.Count
                    + " npcDeaths=" + partialNpcVisible.Deaths + "/" + partialNpcHidden.Deaths
                    + " owned=" + partialOwned.People.Count);
            check("Partial squad view: first discovery spawns only members visible to this guest",
                partialSpawned != null && partialSpawned.People.Count == 1
                    && ReferenceEquals(NetUnits.Find("host-partial-spawn-visible"), partialSpawned.People[0]),
                "spawned=" + (partialSpawned == null ? -1 : partialSpawned.People.Count));

            var rotating = new GroupState { Id = "audit-partial-spawn", Draft = "inf_human", Members = 3,
                CharacterIds = new[] { "second-visible" } };
            object original = NetUnits.Find("host-partial-spawn-visible");
            NetGroups.Apply(new List<GroupState> { rotating });
            object rotated = NetUnits.Find("second-visible");
            check("Partial squad view: changing sight adds the newly visible NPC without recycling an identified body",
                rotated != null && !ReferenceEquals(original, rotated) && partialSpawned.People.Count == 2
                    && ReferenceEquals(NetUnits.Find("host-partial-spawn-visible"), original)
                    && !pendingGroups.Contains(rotating.Id), "bound=" + (rotated != null));
            rotating.Members = 2; rotating.CharacterIds = new[] { "second-visible", "third-visible" };
            NetGroups.Apply(new List<GroupState> { rotating });
            check("Partial squad view: an authoritative roster restores missing NPCs and retires only confirmed losses",
                rotated != null && ReferenceEquals(NetUnits.Find("second-visible"), rotated)
                    && NetUnits.Find("third-visible") != null && NetUnits.Find("host-partial-spawn-visible") == null
                    && ((Person)original).Deaths == 1 && partialSpawned.People.Count == 2, "survivor=" + (rotated != null));

            state.Members = 0; state.CharacterIds = new string[0];
            NetGroups.Apply(new List<GroupState> { state });
            float retiredX, retiredZ;
            check("Entity retirement: native death also clears host group, handle, target and personal lookup mappings",
                local.People.Count == 0 && NetGroups.ByHostId(host.Id) == null && NetGroups.ByHandle(state.Handle) == null
                    && NetUnits.Find("host-enemy-2") == null && !NetGroups.LastTargetOf(host.Id, out retiredX, out retiredZ),
                "members=" + local.People.Count + " retainedGroup=" + (NetGroups.ByHostId(host.Id) != null));
            NetGroups.Apply(new List<GroupState> { state });
            check("Entity retirement: duplicate zero-member state never respawns or kills native bodies twice",
                first.Deaths == 1 && second.Deaths == 1 && NetGroups.ByHostId(host.Id) == null,
                "firstDeaths=" + first.Deaths + " secondDeaths=" + second.Deaths);

            state.Members = 1; state.CharacterIds = new[] { "host-new-1" };
            NetGroups.Apply(new List<GroupState> { state });
            var rebuilt = NetGroups.ByHostId(host.Id) as Group;
            object originalMember = NetUnits.Find("host-new-1");
            check("Entity rebuild: a retired host ID creates a fresh native group and maps its random character ID",
                rebuilt != null && !ReferenceEquals(rebuilt, local) && originalMember != null
                    && ReferenceEquals(originalMember, rebuilt.People[0]), "rebuilt=" + (rebuilt != null));
            state.Members = 2; state.CharacterIds = new[] { "host-new-1", "host-new-2" };
            NetGroups.Apply(new List<GroupState> { state });
            var extraMember = NetUnits.Find("host-new-2") as Person;
            check("Entity growth: a new host member joins the existing group without replacing its survivor",
                rebuilt != null && rebuilt.People.Count == 2 && extraMember != null
                    && ReferenceEquals(NetUnits.Find("host-new-1"), originalMember)
                    && ReferenceEquals(extraMember.NativeGroup, rebuilt),
                "members=" + (rebuilt == null ? -1 : rebuilt.People.Count));
            if (extraMember != null) extraMember.Health.SetHp(63f);
            state.CharacterIds = new[] { "host-new-2", "host-new-3" };
            NetGroups.Apply(new List<GroupState> { state });
            check("Entity replacement: same-size membership changes retire only the omitted body and keep survivor health",
                originalMember is Person && ((Person)originalMember).Health.Hp == 0f
                    && extraMember != null && extraMember.Health.Hp == 63f
                    && NetUnits.Find("host-new-1") == null && NetUnits.Find("host-new-3") != null
                    && ReferenceEquals(NetUnits.Find("host-new-2"), extraMember),
                "survivorHp=" + (extraMember == null ? -1f : extraMember.Health.Hp));
            state.CharacterIds = new[] { "host-all-new-1", "host-all-new-2" };
            NetGroups.Apply(new List<GroupState> { state });
            check("Entity replacement: replacing every member never emits native empty-group lifecycle midway",
                rebuilt != null && rebuilt.EmptyEvents == 0 && rebuilt.People.Count == 2
                    && NetUnits.Find("host-all-new-1") != null && NetUnits.Find("host-all-new-2") != null,
                "emptyEvents=" + (rebuilt == null ? -1 : rebuilt.EmptyEvents));

            int originalCap = NetGroups.MaxPerMessage;
            try
            {
                NetGroups.Reset(); NetGroups.MaxPerMessage = 2;
                for (int i = 0; i < 5; i++)
                { var g = new Group { Id = "audit-private-" + i, Type = "inf_human" }; g.Add(g.Id + "-person"); squads.StubSquads.Add(g); }
                List<GroupState> privateOnly = NetGroups.Collect(true);
                squads.StubSquads.Clear();
                var retiredIds = new HashSet<string>();
                bool bounded = true;
                for (int i = 0; i < 3; i++)
                {
                    List<GroupState> batch = NetGroups.Collect(); bounded &= batch.Count <= 2;
                    foreach (GroupState g in batch) bounded &= g.Members == 0 && retiredIds.Add(g.Id);
                }
                check("Entity retirement: private-only baseline groups retire exactly once across capped batches",
                    privateOnly.Count == 5 && bounded && retiredIds.Count == 5 && NetGroups.Collect().Count == 0,
                    "baseline=" + privateOnly.Count + " distinctRetirements=" + retiredIds.Count);
            }
            finally { NetGroups.MaxPerMessage = originalCap; }

            var shared = new Group { Id = "audit-shared-native" };
            Person sharedIdentity = shared.Add("shared-person"), randomIdentity = shared.Add("random-person");
            NetGroups.Register(shared.Id, shared);
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = shared.Id, Members = 2,
                CharacterIds = new[] { "host-added-person", "shared-person" } } });
            check("Entity identity: native shared-save identities are matched before allocating random bodies to new host IDs",
                ReferenceEquals(NetUnits.Find("shared-person"), sharedIdentity)
                    && ReferenceEquals(NetUnits.Find("host-added-person"), randomIdentity), "sharedBodyPreserved");

            var owned = new Group { Id = "audit-owned-disband" };
            Person resident = owned.Add("audit-owned-resident");
            NetGroups.Register(owned.Id, owned);
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = owned.Id, Owner = "p1", Members = 0 } });
            check("Entity owned retirement: disbanding a player squad detaches its resident without killing it",
                owned.People.Count == 0 && resident.Health.Hp == 100f && resident.Deaths == 0
                    && NetGroups.ByHostId(owned.Id) == null, "hp=" + resident.Health.Hp + " deaths=" + resident.Deaths);

            var capped = new Group { Id = "audit-capped-members" };
            Person cappedFirst = capped.Add("random-capped-first"), cappedSecond = capped.Add("random-capped-second"),
                cappedSurvivor = capped.Add("random-capped-survivor");
            NetGroups.Register(capped.Id, capped);
            var cappedState = new GroupState { Id = capped.Id, Members = 3,
                CharacterIds = new[] { "capped-first", "capped-second", "capped-survivor" } };
            NetGroups.Apply(new List<GroupState> { cappedState });
            int originalTrim = NetGroups.TrimPerTick;
            try
            {
                NetGroups.TrimPerTick = 1; cappedState.Members = 1;
                cappedState.CharacterIds = new[] { "capped-survivor" };
                NetGroups.Apply(new List<GroupState> { cappedState });
                bool firstPass = cappedFirst.Deaths + cappedSecond.Deaths == 1 && capped.People.Count == 2;
                NetGroups.ApplyPending();
                check("Entity trimming: pending reconciliation respects its per-apply death cap and keeps the exact survivor",
                    firstPass && capped.People.Count == 1 && ReferenceEquals(capped.People[0], cappedSurvivor)
                        && cappedFirst.Deaths == 1 && cappedSecond.Deaths == 1 && cappedSurvivor.Health.Hp == 100f,
                    "members=" + capped.People.Count + " deaths=" + (cappedFirst.Deaths + cappedSecond.Deaths));
            }
            finally { NetGroups.TrimPerTick = originalTrim; }

            var failedRetirement = new Group { Id = "audit-failed-retirement", FailRetirementOnce = true };
            Person retiring = failedRetirement.Add("audit-retiring-person");
            NetGroups.Register(failedRetirement.Id, failedRetirement);
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = failedRetirement.Id, Members = 0,
                FastWatermark = 20U } });
            bool retainedForRetry = ReferenceEquals(NetGroups.ByHostId(failedRetirement.Id), failedRetirement)
                && retiring.Health.Hp == 100f;
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = failedRetirement.Id, Members = 1,
                FastSequence = 20U } }, accepted);
            check("Group ordering: a delayed fast frame cannot cancel a pending reliable retirement",
                accepted.Count == 0, "accepted=" + accepted.Count);
            NetGroups.ApplyPending();
            check("Entity retirement recovery: a native failure keeps the body pending until retirement actually succeeds",
                retainedForRetry && retiring.Deaths == 1 && failedRetirement.People.Count == 0
                    && NetGroups.ByHostId(failedRetirement.Id) == null,
                "pending=" + retainedForRetry + " deaths=" + retiring.Deaths);

            int previousBudget = NetUnits.MaxPerTick;
            try
            {
                bool ready = false;
                NetUnits.MaxPerTick = 2;
                NetUnits.Spawn = state => ready && state.Id == "late-ready" ? new Person { Id = state.Id } : null;
                NetUnits.Apply(new List<UnitState> { new UnitState { Id = "waiting-one", Info = "{}" },
                    new UnitState { Id = "waiting-two", Info = "{}" }, new UnitState { Id = "late-ready", Info = "{}" } });
                ready = true; NetUnits.ApplyPending(); NetUnits.ApplyPending();
                check("Pending residents make progress behind temporarily unavailable definitions",
                    NetUnits.Find("late-ready") != null, "two retries with a two-person budget");
            }
            finally { NetUnits.MaxPerTick = previousBudget; }

            var destroyed = new Person { Id = "audit-destroyed-resident" };
            ((IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null))[destroyed.Id] = destroyed;
            UnityEngine.Object.Destroy(destroyed);
            int spawned = 0; Person replacement = null;
            NetUnits.Spawn = definition => { spawned++; return replacement = new Person { Id = definition.Id }; };
            NetUnits.Apply(new List<UnitState> { new UnitState { Id = destroyed.Id, Info = "{}", X = 12f, Z = 34f } });
            check("Entity lifetime: a destroyed Unity wrapper is replaced from the authoritative definition",
                spawned == 1 && replacement != null && ReferenceEquals(NetUnits.Find(destroyed.Id), replacement)
                    && replacement.Position.x == 12f, "spawned=" + spawned);
            UnityEngine.Object.Destroy(replacement);
            check("Entity lifetime: Find refuses a destroyed cached wrapper before a replacement packet arrives",
                NetUnits.Find(destroyed.Id) == null, "destroyedWrapperRejected");
            var deathAnimation = new Person { Id = "audit-death-animation" }; deathAnimation.Health.Kill(Gameplay.Units.SubtractionHpReason.Enemy);
            ((IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null))[deathAnimation.Id] = deathAnimation;
            NetUnits.Apply(new List<UnitState> { new UnitState { Id = deathAnimation.Id, Info = "{}", X = 21f } });
            check("Entity lifetime: a native death-animation wrapper stays the same body until Unity destroys it",
                spawned == 1 && ReferenceEquals(NetUnits.Find(deathAnimation.Id), deathAnimation) && deathAnimation.Position.x == 21f,
                "spawned=" + spawned);

            NetGroups.Reset(); NetHorde.Reset(); NetHorde.Bind();
            var factory = new Gameplay.Units.Swarms.Swarm.Factory();
            set(typeof(NetHorde), "_factoryInstance", factory);
            set(typeof(NetHorde), "_swarmFactoryCreate", factory.GetType().GetMethod("Create"));
            set(typeof(NetHorde), "_spawnerCreate", null);
            set(typeof(NetHorde), "_groupsConfig", drafts);
            set(typeof(NetHorde), "_getDraftByName", typeof(InfectedRegressionTests.Drafts).GetMethod("GetDraftByName"));
            set(typeof(NetHorde), "_build", typeof(Builder).GetMethod("Build"));
            var wave = new WaveState { Id = "audit-destroyed-wave" };
            wave.Groups.Add(new WaveGroup { HostGroupId = "audit-wave-group", Draft = "inf_human", Members = 2 });
            NetHorde.ApplyWave(wave);
            object oldPhysical = NetGroups.ByHostId("audit-wave-group");
            var waveRoster = new GroupState { Id = "audit-wave-group", Draft = "inf_human", Members = 2,
                CharacterIds = new[] { "audit-wave-person-1", "audit-wave-person-2" } };
            NetGroups.Apply(new List<GroupState> { waveRoster });
            int waveWounds = NetCombat.Apply(NetCmd.DecCombat(NetCmd.EncCombat(new List<CombatState> {
                new CombatState { Id = "audit-wave-person-1", Hp01 = .4f } }).Payload));
            check("Entity message order: Wave before Groups reuses its native body and binds later combat identities",
                ReferenceEquals(NetGroups.ByHostId("audit-wave-group"), oldPhysical) && waveWounds == 1
                    && Math.Abs(((Group)oldPhysical).People[0].Health.Hp - 40f) < .4f
                    && factory.Created[0].Groups.Count == 1, "wounds=" + waveWounds);
            UnityEngine.Object.Destroy((UnityEngine.Object)oldPhysical);
            NetHorde.ApplyWave(wave);
            object freshPhysical = NetGroups.ByHostId("audit-wave-group");
            check("Entity wave lifetime: a destroyed physical group is rebuilt on the same authoritative wave",
                GameBridge.Alive(freshPhysical) && !ReferenceEquals(oldPhysical, freshPhysical)
                    && NetUnits.Find("audit-wave-person-1") == null,
                "freshPhysical=" + GameBridge.Alive(freshPhysical));
            UnityEngine.Object.Destroy(factory.Created[0]);
            NetHorde.ApplyWave(wave);
            check("Entity wave lifetime: a destroyed swarm is recreated and adopts its surviving native physical group",
                factory.Created.Count == 2 && factory.Created[1].Groups.Count == 1
                    && ReferenceEquals(factory.Created[1].Groups[0], freshPhysical), "swarms=" + factory.Created.Count);
            wave.Groups.Clear(); NetHorde.ApplyWave(wave);
            check("Entity wave retirement: removing a physical wave group clears the destination mapping",
                NetGroups.ByHostId("audit-wave-group") == null, "retainedGroup=" + (NetGroups.ByHostId("audit-wave-group") != null));

            var projectedWave = new WaveState { Id = "fog-wave", Partial = true };
            projectedWave.Groups.Add(new WaveGroup { HostGroupId = "fog-wave-group", Draft = "inf_human", Members = 3 });
            NetHorde.ApplyWave(projectedWave);
            bool waitedForRoster = NetGroups.ByHostId("fog-wave-group") == null;
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = "fog-wave-group", Draft = "inf_human",
                Members = 3, CharacterIds = new[] { "fog-wave-visible" } } });
            var projectedGroup = NetGroups.ByHostId("fog-wave-group") as Group;
            NetHorde.ApplyWave(projectedWave);
            var projectedSwarm = factory.Created[factory.Created.Count - 1];
            check("Partial squad view: an early scouted wave adopts the visible roster instead of spawning hidden members",
                waitedForRoster && projectedGroup != null && projectedGroup.People.Count == 1
                    && projectedSwarm.Groups.Count == 1 && ReferenceEquals(projectedSwarm.Groups[0], projectedGroup),
                "waited=" + waitedForRoster + " attached=" + projectedSwarm.Groups.Count);

            var virtuals = new Gameplay.Units.Enemy.VirtualGroupsController();
            scene.Container.Values[virtuals.GetType()] = virtuals; GameBridge.ClearResolveCache();
            var partial = new WaveState { Id = "audit-partial-conversion" };
            partial.Groups.Add(new WaveGroup { HostGroupId = "audit-pending-virtual", Draft = "missing-draft", Members = 2, Virtual = true });
            partial.Groups.Add(new WaveGroup { HostGroupId = "audit-ready-physical", Draft = "inf_human", Members = 2 });
            NetHorde.ApplyWave(partial);
            var partialSwarm = factory.Created[factory.Created.Count - 1];
            partial.Groups[0].Draft = "inf_human";
            NetHorde.ApplyWave(partial);
            check("Entity wave recovery: a failed virtual build cannot let physical attachment permanently block its retry",
                partialSwarm.VirtualGroups.Count == 1 && partialSwarm.Groups.Count == 1,
                "virtual=" + partialSwarm.VirtualGroups.Count + " physical=" + partialSwarm.Groups.Count);

            NetGroups.Reset(); NetHorde.Reset();
            var failingFactory = new ThrowingSwarmFactory();
            set(typeof(NetHorde), "_factoryInstance", failingFactory);
            set(typeof(NetHorde), "_swarmFactoryCreate", failingFactory.GetType().GetMethod("Create"));
            set(typeof(NetHorde), "_swarmAdd", typeof(ThrowingSwarm).GetMethod("Add", new[] { typeof(Gameplay.Units.Group) }));
            var failedWave = new WaveState { Id = "audit-add-failure" };
            failedWave.Groups.Add(new WaveGroup { HostGroupId = "audit-add-group", Draft = "inf_human", Members = 2 });
            NetHorde.ApplyWave(failedWave);
            bool rolledBack = failingFactory.Created.Count == 1 && failingFactory.Created[0].Groups.Count == 0
                && NetGroups.ByHostId("audit-add-group") == null;
            NetHorde.ApplyWave(failedWave);
            check("Entity wave recovery: native Add failure rolls back its partial attachment and a later snapshot retries once",
                rolledBack && failingFactory.Created[0].Groups.Count == 1
                    && GameBridge.Alive(NetGroups.ByHostId("audit-add-group")),
                "rolledBack=" + rolledBack + " physical=" + failingFactory.Created[0].Groups.Count);
        }
        finally
        {
            NetGroups.Reset(); NetUnits.Unbind(); NetCombat.Reset(); NetHorde.Reset(); NetUnits.Spawn = originalSpawn;
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            if (originalScenes == null) Resources.All.Remove(typeof(Zenject.SceneContext));
            else Resources.All[typeof(Zenject.SceneContext)] = originalScenes;
            UnityEngine.Time.unscaledTime = originalTime; GameBridge.ClearResolveCache();
        }
    }
}
