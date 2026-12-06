using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditHordeNativeLifecycleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    public sealed class Draft { public object CharacterDraft = new object(); }
    public sealed class MemberInfo { }
    public sealed class Virtual : Gameplay.Units.Virtual.VirtualGroup
    {
        public Draft Draft { get; } = new Draft();
        public bool IsInSwarm { get; set; }
        public string Fraction { get { return "Infected"; } }
        public int Added;
        public bool RefuseRetirement;
        public void Add(FullAuditHordeContractRegressionTests.VirtualMember member)
        { StubCharacters.Add(member); Added++; }
        public new void KillAllCharacters(Gameplay.Units.SubtractionHpReason reason = Gameplay.Units.SubtractionHpReason.None)
        { if (!RefuseRetirement) base.KillAllCharacters(reason); }
    }
    public class MemberFactory
    {
        public int Created;
        public bool FailNext;
        public FullAuditHordeContractRegressionTests.VirtualMember Create(Virtual group, MemberInfo info, object draft)
        {
            if (FailNext) { FailNext = false; throw new InvalidOperationException("native member factory refused"); }
            Created++; return new FullAuditHordeContractRegressionTests.VirtualMember(group.StubCharacters);
        }
    }
    public sealed class VirtualController
    {
        public readonly List<Virtual> Created = new List<Virtual>();
        public IReadOnlyList<Virtual> Groups { get { return Created; } }
        public Virtual Create(object draft, int count)
        {
            var group = new Virtual { ID = "native-virtual-" + Created.Count, Type = "inf_human" };
            for (int i = 0; i < count; i++) group.Add(new FullAuditHordeContractRegressionTests.VirtualMember(group.StubCharacters));
            Created.Add(group); return group;
        }
    }
    public sealed class Events
    {
        public int Queued, RandomDraws, Spawned;
        private bool SpawnHorde(object draft) { Queued++; return true; }
        private IEnumerator SpawnGroupFromAction(object draft, object position)
        { RandomDraws++; Spawned++; yield return null; }
        public bool RunAction()
        {
            object[] state = { false };
            bool run = InvokePrefix("EventSpawnPrefix", ".SpawnHorde", state);
            return run ? SpawnHorde(new object()) : (bool)state[0];
        }
        public IEnumerator QueueBeforeJoining() { return SpawnGroupFromAction(new object(), new object()); }
        public bool Step(IEnumerator work)
        {
            object[] state = { false };
            bool run = InvokePrefix("EventStepPrefix", ".MoveNext", state);
            return run ? work.MoveNext() : (bool)state[0];
        }
    }
    public sealed class Physical : Gameplay.Units.Group
    {
        private bool _isVisible = true;
        public string Fraction { get { return "Infected"; } }
        public readonly List<object> People = new List<object>();
        public bool RefuseRetirement;
        public IReadOnlyList<object> Characters { get { return People; } }
        public bool IsVisible() { return _isVisible; }
        public void Show() { _isVisible = true; }
        public void MoveTo(Vector3 position) { transform.position = position; }
        public void KillAllCharacters(Gameplay.Units.SubtractionHpReason reason = Gameplay.Units.SubtractionHpReason.None)
        { if (!RefuseRetirement) People.Clear(); }
    }
    public sealed class PhysicalBuilder
    {
        public readonly List<Physical> Created = new List<Physical>();
        private int _count;
        public void Clear() { _count = 0; }
        public void SetCharactersCountToCreate(int count) { _count = count; }
        public void SetPosition(Vector3 position) { }
        public Physical Build(object draft)
        {
            var group = new Physical { Id = "local-physical-" + Created.Count, Type = "inf_human" };
            for (int i = 0; i < _count; i++) group.People.Add(new HordeVisibilityRegressionTests.Character());
            Created.Add(group); return group;
        }
    }
    private sealed class Fixture : IDisposable
    {
        internal readonly Zenject.SceneContext Scene = new Zenject.SceneContext();
        internal readonly VirtualController Virtuals = new VirtualController();
        internal readonly MemberFactory Members = new Gameplay.Units.Virtual.VirtualCharacter.Factory();
        internal readonly Gameplay.Units.Swarms.Swarm.Factory Swarms = new Gameplay.Units.Swarms.Swarm.Factory();
        internal readonly Gameplay.Units.Spawning.SwarmSpawner Spawner = new Gameplay.Units.Spawning.SwarmSpawner();
        private readonly Dictionary<string, Type> _types;
        private readonly Dictionary<string, Type> _oldTypes;
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private readonly UnityEngine.Object[] _scenes;
        private readonly HashSet<string> _patches = new HashSet<string>(HarmonyLib.Harmony.Active);
        internal Fixture()
        {
            _types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            _oldTypes = new Dictionary<string, Type>(_types);
            foreach (Type owner in new[] { typeof(NetHorde), typeof(NetGroups) })
                foreach (FieldInfo field in owner.GetFields(Hidden | BindingFlags.Public))
                    if (!field.IsLiteral && !field.IsInitOnly) _saved[field] = field.GetValue(null);
            Resources.All.TryGetValue(typeof(Zenject.SceneContext), out _scenes);
            _types["EventsSystem.EventsSystemController"] = typeof(Events);
            _types["Gameplay.Units.Virtual.VirtualCharacter+Factory"] = typeof(MemberFactory);
            _types["Controllers.CharacterLogic.CharacterInfo"] = typeof(MemberInfo);
            Scene.Container.Values[typeof(Gameplay.Units.Enemy.VirtualGroupsController)] = Virtuals;
            Scene.Container.Values[typeof(MemberFactory)] = Members;
            Scene.Container.Values[typeof(Gameplay.Units.Virtual.VirtualCharacter.Factory)] = Members;
            Scene.Container.Values[typeof(Gameplay.Units.Swarms.Swarm.Factory)] = Swarms;
            Scene.Container.Values[typeof(Gameplay.Units.Spawning.SwarmSpawner)] = Spawner;
            Scene.Container.Values[typeof(Gameplay.Units.GroupBuilder)] = new Gameplay.Units.GroupBuilder();
            Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { Scene };
            GameBridge.ClearResolveCache(); NetHorde.Uninstall(); NetHorde.Reset(); NetGroups.Reset(); NetHorde.Bind(); Configure();
        }
        internal void Configure()
        {
            Set("_groupsConfig", new InfectedRegressionTests.Drafts());
            Set("_getDraftByName", typeof(InfectedRegressionTests.Drafts).GetMethod("GetDraftByName"));
            Set("_factoryInstance", Swarms); Set("_swarmFactoryCreate", Swarms.GetType().GetMethod("Create"));
            Set("_spawnerCreate", null);
        }
        private static void Set(string name, object value)
        { typeof(NetHorde).GetField(name, Hidden).SetValue(null, value); }
        public void Dispose()
        {
            InvokePublic("ResetRoomTransient", false, false);
            NetHorde.Uninstall(); NetHorde.Reset(); NetGroups.Reset();
            foreach (var pair in _saved) pair.Key.SetValue(null, pair.Value);
            _types.Clear(); foreach (var pair in _oldTypes) _types[pair.Key] = pair.Value;
            if (_scenes == null) Resources.All.Remove(typeof(Zenject.SceneContext));
            else Resources.All[typeof(Zenject.SceneContext)] = _scenes;
            HarmonyLib.Harmony.Active.Clear(); foreach (string patch in _patches) HarmonyLib.Harmony.Active.Add(patch);
            GameBridge.ClearResolveCache();
        }
    }
    internal static void Run(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var events = new Events(); IEnumerator pending = events.QueueBeforeJoining();
            bool installed = NetHorde.Install(false); NetHorde.Suppress();
            bool accepted = events.RunAction(); bool stepped = events.Step(pending);
            check("Horde native: guest event action and an already queued coroutine cannot draw or spawn",
                installed && accepted && !stepped && events.Queued == 0 && events.RandomDraws == 0 && events.Spawned == 0,
                "installed=" + installed + " queued=" + events.Queued + " spawned=" + events.Spawned);
            NetHorde.Resume(); events.RunAction(); events.Step(events.QueueBeforeJoining());
            check("Horde native: the same event entry remains native while offline",
                events.Queued == 1 && events.RandomDraws == 1 && events.Spawned == 1, "spawned=" + events.Spawned);
            NetHorde.Suppress(); InvokePublic("ResetRoomTransient", true, false); NetHorde.Uninstall(); NetHorde.Reset();
            var disconnected = new Events(); disconnected.RunAction(); disconnected.Step(disconnected.QueueBeforeJoining());
            check("Horde native: a retained guest world keeps event guards throughout transport loss",
                NetHorde.Suppressed && disconnected.Queued == 0 && disconnected.Spawned == 0,
                "suppressed=" + NetHorde.Suppressed + " spawned=" + disconnected.Spawned);
            InvokePublic("ResetRoomTransient", false, false);
            NetHorde.Uninstall(); fixture.Configure();
        }
        using (var fixture = new Fixture())
        {
            var wave = Wave("native-growth", "growing-virtual", 2); Deliver(wave);
            Virtual original = fixture.Virtuals.Created[0];
            wave.Groups[0].Members = 5; Deliver(wave);
            check("Horde native: virtual growth uses the member factory and native Add without replacing the group",
                original.StubCharacters.Count == 5 && fixture.Virtuals.Created.Count == 1
                && fixture.Members.Created == 3 && ReferenceEquals(fixture.Swarms.Created[0].VirtualGroups[0], original),
                "members=" + original.StubCharacters.Count + " factory=" + fixture.Members.Created);
            fixture.Members.FailNext = true; wave.Groups[0].Members = 7; Deliver(wave);
            check("Horde native: member factory failure preserves the existing group and its survivors",
                original.StubCharacters.Count == 5 && fixture.Virtuals.Created.Count == 1,
                "members=" + original.StubCharacters.Count);
            Deliver(wave); Deliver(wave);
            check("Horde native: replay recovers failed growth once and then stays idempotent",
                original.StubCharacters.Count == 7 && fixture.Virtuals.Created.Count == 1 && fixture.Members.Created == 5,
                "members=" + original.StubCharacters.Count + " factory=" + fixture.Members.Created);
            original.RefuseRetirement = true; wave.Groups.Clear(); Deliver(wave);
            check("Horde native: failed empty-wave retirement keeps its indexed native body for retry",
                NetHorde.SeenWave(wave.Id) && original.StubCharacters.Count == 7
                && fixture.Swarms.Created[0].VirtualGroups.Count == 1,
                "seen=" + NetHorde.SeenWave(wave.Id) + " attached=" + fixture.Swarms.Created[0].VirtualGroups.Count);
            original.RefuseRetirement = false; InvokePublic("ApplyPending");
            check("Horde native: the main-thread pending pass completes a one-shot retirement after refusal clears",
                !NetHorde.SeenWave(wave.Id) && original.Retired && fixture.Swarms.Created[0].VirtualGroups.Count == 0,
                "retired=" + original.Retired);
        }
        using (var fixture = new Fixture())
        {
            Virtual loose = fixture.Virtuals.Create(new object(), 4); loose.ID = "event-loose"; loose.transform.position = new Vector3(90, 0, 110);
            Virtual joined = fixture.Virtuals.Create(new object(), 3); joined.ID = "event-in-swarm"; joined.IsInSwarm = true;
            var native = fixture.Spawner.CreateSwarm("native-host-wave"); native.Add(joined);
            var message = InvokePublic("CollectVirtualGroups") as NetMessage;
            WaveState state = message == null ? null : NetCmd.DecWave(message.Payload);
            check("Horde native: standalone virtual inventory excludes groups already owned by a real native swarm",
                message != null && message.Type == NetMsg.Wave && state.Id == NetHorde.VirtualGroupsId
                && state.Groups.Count == 1 && state.Groups[0].HostGroupId == loose.ID && state.Groups[0].X == 90,
                "message=" + (message == null ? "missing" : message.Type.ToString()) + " count=" + (state == null ? -1 : state.Groups.Count));
            fixture.Virtuals.Created.Clear(); fixture.Spawner.StubSwarms.Clear();
            if (message != null) { InvokePublic("ApplyWaveMessage", message); InvokePublic("ApplyWaveMessage", message); }
            check("Horde native: virtual inventory creates one loose native body and no synthetic swarm",
                fixture.Virtuals.Created.Count == 1 && fixture.Virtuals.Created[0].StubCharacters.Count == 4
                && !fixture.Virtuals.Created[0].IsInSwarm && fixture.Swarms.Created.Count == 0,
                "virtuals=" + fixture.Virtuals.Created.Count + " swarms=" + fixture.Swarms.Created.Count);
            Virtual mirror = fixture.Virtuals.Created[0];
            state.Groups[0].Members = 6; fixture.Members.FailNext = true;
            InvokePublic("BeginBaseline"); InvokePublic("ApplyWaveMessage", NetCmd.EncWave(state)); InvokePublic("CompleteBaseline");
            check("Horde native: an incomplete growth in the reconnect inventory retains the wanted loose group",
                !mirror.Retired && mirror.StubCharacters.Count == 4 && fixture.Virtuals.Created.Count == 1,
                "retired=" + mirror.Retired + " members=" + mirror.StubCharacters.Count);
            InvokePublic("ApplyWaveMessage", NetCmd.EncWave(state));
            check("Horde native: the next authoritative inventory repairs the retained group's failed baseline growth",
                !mirror.Retired && mirror.StubCharacters.Count == 6 && fixture.Virtuals.Created.Count == 1,
                "members=" + mirror.StubCharacters.Count + " bodies=" + fixture.Virtuals.Created.Count);
            var empty = new WaveState { Id = NetHorde.VirtualGroupsId };
            InvokePublic("ApplyWaveMessage", NetCmd.EncWave(empty));
            check("Horde native: empty virtual inventory retires only its mirrored loose groups",
                fixture.Virtuals.Created.Count == 1 && fixture.Virtuals.Created[0].Retired && !joined.Retired,
                "originalHostRetired=" + joined.Retired);
        }
        using (var fixture = new Fixture())
        {
            var wave = Wave("reconnect-existing-wave", "same-virtual", 3); Deliver(wave);
            Virtual original = fixture.Virtuals.Created[0];
            bool supported = InvokePublic("ResetRoomTransient", true, false) != null;
            NetHorde.Uninstall(); NetHorde.Reset(); NetGroups.Reset(); NetHorde.Bind(); fixture.Configure();
            InvokePublic("BeginBaseline"); Deliver(wave); InvokePublic("CompleteBaseline");
            check("Horde native: transport reset and a repeated baseline retain the existing native mirror identity",
                supported && fixture.Swarms.Created.Count == 1 && fixture.Virtuals.Created.Count == 1 && !original.Retired,
                "swarms=" + fixture.Swarms.Created.Count + " virtuals=" + fixture.Virtuals.Created.Count);
            InvokePublic("ResetRoomTransient", true, false); NetHorde.Reset();
            InvokePublic("BeginBaseline"); InvokePublic("CompleteBaseline");
            check("Horde native: a complete reconnect baseline retires a wave removed while the guest was away",
                original.Retired && !NetHorde.SeenWave(wave.Id), "retired=" + original.Retired);
        }
        using (var fixture = new Fixture())
        {
            var builder = new PhysicalBuilder();
            fixture.Scene.Container.Values[typeof(Gameplay.Units.GroupBuilder)] = builder; GameBridge.ClearResolveCache();
            Action<string, object> set = (name, value) => typeof(NetGroups).GetField(name, Hidden).SetValue(null, value);
            set("_bound", true); set("_id", typeof(Physical).GetProperty("Id")); set("_type", typeof(Physical).GetProperty("Type"));
            set("_characters", typeof(Physical).GetProperty("Characters")); set("_moveTo", typeof(Physical).GetMethod("MoveTo"));
            set("_killAll", typeof(Physical).GetMethod("KillAllCharacters"));
            set("_build", typeof(PhysicalBuilder).GetMethod("Build")); set("_groupsConfig", new InfectedRegressionTests.Drafts());
            set("_getDraftByName", typeof(InfectedRegressionTests.Drafts).GetMethod("GetDraftByName"));
            Action<string, object> setHorde = (name, value) => typeof(NetHorde).GetField(name, Hidden).SetValue(null, value);
            setHorde("_groupCharacters", typeof(Physical).GetProperty("Characters"));
            setHorde("_groupChars", typeof(Physical).GetProperty("Characters"));
            setHorde("_groupIsVisible", typeof(Physical).GetField("_isVisible", BindingFlags.Instance | BindingFlags.NonPublic));
            setHorde("_groupShow", typeof(Physical).GetMethod("Show"));
            setHorde("_characterGameObject", typeof(HordeVisibilityRegressionTests.Character).GetProperty("gameObject"));
            setHorde("_characterView", typeof(HordeVisibilityRegressionTests.Character).GetProperty("View"));
            setHorde("_viewGameObject", typeof(HordeVisibilityRegressionTests.View).GetProperty("gameObject"));
            setHorde("_characterIsInsideEnterable", typeof(HordeVisibilityRegressionTests.Character).GetMethod("IsInsideEnterable"));
            setHorde("_gameObjectActiveSelf", typeof(HordeVisibilityRegressionTests.ObjectState).GetProperty("activeSelf"));
            setHorde("_gameObjectActiveInHierarchy", typeof(HordeVisibilityRegressionTests.ObjectState).GetProperty("activeInHierarchy"));
            setHorde("_harmony", new HarmonyLib.Harmony("ifz.audit.horde-visible-guest"));
            setHorde("_suppress", true);
            var states = new List<GroupState> { new GroupState { Id = "loose-physical-event", Draft = "inf_human", Members = 4 } };
            DeliverGroups(states);
            check("Horde native: loose physical event groups participate in actual model visibility diagnostics",
                NetHorde.DiagnosticHealthy && NetHorde.VisibleGroups == 1 && NetHorde.InvisibleGroups == 0,
                "healthy=" + NetHorde.DiagnosticHealthy + " visible=" + NetHorde.VisibleGroups);
            check("Horde native: loose physical samples do not inflate the number of native waves received",
                NetHorde.ReceivedWaves == 0, "nativeWaves=" + NetHorde.ReceivedWaves);
            object original = NetGroups.ByHostId(states[0].Id);
            InvokePublic("ResetRoomTransient", true, false); NetHorde.Reset(); NetGroups.Reset();
            InvokePublic("BeginBaseline"); DeliverGroups(states); InvokePublic("CompleteBaseline");
            check("Horde native: the existing Groups route retains loose physical event aliases across reconnect",
                builder.Created.Count == 1 && ReferenceEquals(original, NetGroups.ByHostId(states[0].Id)),
                "bodies=" + builder.Created.Count);
            var physical = (Physical)original; physical.RefuseRetirement = true; states[0].Members = 0; DeliverGroups(states);
            InvokePublic("ResetRoomTransient", true, false); NetHorde.Reset(); NetGroups.Reset();
            InvokePublic("BeginBaseline"); InvokePublic("CompleteBaseline");
            physical.RefuseRetirement = false; InvokePublic("ApplyPending");
            check("Horde native: reconnect retains and finishes a physical retirement that previously failed",
                physical.People.Count == 0 && NetGroups.ByHostId(states[0].Id) == null,
                "remaining=" + physical.People.Count);
        }
        using (var fixture = new Fixture())
        {
            var wave = Wave("becoming-host", "native-now-authoritative", 2); Deliver(wave);
            Virtual original = fixture.Virtuals.Created[0];
            InvokePublic("ResetRoomTransient", false, true); NetHorde.Reset();
            check("Horde native: a host transport reset never kills the native objects in its authoritative scene",
                !original.Retired && original.StubCharacters.Count == 2, "retired=" + original.Retired);
        }
        PendingFairness(check);
        Integration(check);
    }

    private static void PendingFairness(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            for (int i = 0; i < 9; i++)
            {
                string id = "blocked-wave-" + i;
                Deliver(Wave(id, "blocked-group-" + i, 1));
                fixture.Virtuals.Created[i].RefuseRetirement = true;
                Deliver(new WaveState { Id = id });
            }
            fixture.Virtuals.Created[8].RefuseRetirement = false;
            NetHorde.ApplyPending(); NetHorde.ApplyPending();
            check("Horde pending: eight blocked wave retirements cannot starve a later recoverable wave",
                fixture.Virtuals.Created[8].Retired && !fixture.Virtuals.Created[0].Retired,
                "laterRetired=" + fixture.Virtuals.Created[8].Retired);
        }
        using (var fixture = new Fixture())
        {
            var inventory = new WaveState { Id = NetHorde.VirtualGroupsId };
            for (int i = 0; i < 9; i++) inventory.Groups.Add(new WaveGroup { HostGroupId = "pending-loose-" + i,
                Draft = "inf_human", Members = 1, Virtual = true });
            NetHorde.ApplyVirtualGroups(NetCmd.EncWave(inventory).Payload);
            foreach (Virtual group in fixture.Virtuals.Created) group.RefuseRetirement = true;
            NetHorde.ApplyVirtualGroups(NetCmd.EncWave(new WaveState { Id = NetHorde.VirtualGroupsId }).Payload);
            fixture.Virtuals.Created[8].RefuseRetirement = false;
            NetHorde.ApplyPending(); NetHorde.ApplyPending();
            check("Horde pending: eight blocked loose retirements cannot starve a later recoverable group",
                fixture.Virtuals.Created[8].Retired && !fixture.Virtuals.Created[0].Retired,
                "laterRetired=" + fixture.Virtuals.Created[8].Retired);
        }
    }

    private static void Integration(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_s", "_session", "_hosting", "_guestRecovery" })
        {
            FieldInfo field = typeof(NetPatches).GetField(name, Hidden);
            saved[field] = field.GetValue(null);
        }
        try
        {
            using (var fixture = new Fixture())
            using (var session = new NetSession(NetRole.Client, "1.3.6"))
            {
                Action<string, object> set = (name, value) => typeof(NetPatches).GetField(name, Hidden).SetValue(null, value);
                set("_s", new MultiplayerSection()); set("_hosting", false); set("_session", session);
                typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session });
                var inventory = Wave(NetHorde.VirtualGroupsId, "journey-loose-virtual", 3);
                session.OnWave(NetCmd.EncWave(inventory));
                check("Horde journey: the real session Wave receiver routes loose inventory without creating a swarm",
                    fixture.Virtuals.Created.Count == 1 && fixture.Swarms.Created.Count == 0,
                    "virtuals=" + fixture.Virtuals.Created.Count + " swarms=" + fixture.Swarms.Created.Count);
                Virtual retained = fixture.Virtuals.Created[0];
                set("_guestRecovery", true);
                typeof(NetPatches).GetMethod("ResetRoomTransient", Hidden).Invoke(null, new object[] { false });
                NetHorde.Uninstall(); NetHorde.Reset(); NetGroups.Reset(); NetHorde.BeginBaseline();
                check("Horde journey: the room transport reset preserves the retained guest's native body",
                    !retained.Retired && retained.StubCharacters.Count == 3 && NetHorde.Suppressed,
                    "retired=" + retained.Retired + " suppressed=" + NetHorde.Suppressed);
                NetHorde.CompleteBaseline();
                NetHorde.ApplyVirtualGroups(NetCmd.EncWave(inventory).Payload);
                retained = fixture.Virtuals.Created[fixture.Virtuals.Created.Count - 1];
                bool existedBeforeBaseline = !retained.Retired && retained.StubCharacters.Count == 3;
                NetHorde.BeginBaseline();
                session.OnBaselineReady();
                check("Horde journey: the real baseline callback retires an absent retained group",
                    existedBeforeBaseline && retained.Retired && retained.StubCharacters.Count == 0, "retired=" + retained.Retired);
                set("_hosting", true);
                var source = (IEnumerable<NetMessage>)typeof(NetPatches).GetMethod("InitialStateStream", Hidden)
                    .Invoke(null, new object[] { null });
                int index = 0, inventoryIndex = -1, readyIndex = -1;
                foreach (NetMessage message in source)
                {
                    if (message != null && message.Type == NetMsg.Wave
                        && NetCmd.DecWave(message.Payload).Id == NetHorde.VirtualGroupsId) inventoryIndex = index;
                    if (message != null && message.Type == NetMsg.BaselineReady) readyIndex = index;
                    index++;
                }
                check("Horde journey: the complete joining baseline includes loose inventory before readiness",
                    inventoryIndex >= 0 && readyIndex > inventoryIndex, "inventory=" + inventoryIndex + " ready=" + readyIndex);
            }
        }
        finally { foreach (var pair in saved) pair.Key.SetValue(null, pair.Value); }
    }
    private static WaveState Wave(string id, string group, int members)
    { var wave = new WaveState { Id = id }; wave.Groups.Add(new WaveGroup { HostGroupId = group, Draft = "inf_human", Members = members, Virtual = true }); return wave; }
    private static void Deliver(WaveState wave) { NetHorde.ApplyWave(NetCmd.DecWave(NetCmd.EncWave(wave).Payload)); }
    private static void DeliverGroups(List<GroupState> groups)
    {
        byte[] payload = NetCmd.EncGroups(groups).Payload;
        MethodInfo apply = typeof(NetHorde).GetMethod("ApplyPhysicalGroups", BindingFlags.Static | BindingFlags.Public);
        if (apply == null) NetGroups.Apply(NetCmd.DecGroups(payload)); else apply.Invoke(null, new object[] { payload });
    }
    private static object InvokePublic(string name, params object[] arguments)
    { MethodInfo method = typeof(NetHorde).GetMethod(name, BindingFlags.Static | BindingFlags.Public); return method == null ? null : method.Invoke(null, arguments); }
    private static bool InvokePrefix(string name, string suffix, object[] arguments)
    {
        MethodInfo method = typeof(NetHorde).GetMethod(name, Hidden);
        bool patched = false; foreach (string patch in HarmonyLib.Harmony.Active)
            if (patch.StartsWith("ifz.modpack.horde|", StringComparison.Ordinal) && patch.Contains(suffix + "|True|")) patched = true;
        return method == null || !patched || (bool)method.Invoke(null, arguments);
    }
}

namespace Gameplay.Units.Virtual
{
    internal sealed class VirtualCharacter
    {
        public sealed class Factory : FullAuditHordeNativeLifecycleRegressionTests.MemberFactory { }
    }
}
