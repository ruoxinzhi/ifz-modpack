using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditHordeContractRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    public sealed class VirtualMember
    {
        public VirtualHealth Health { get; private set; }
        public VirtualMember(List<object> roster) { Health = new VirtualHealth(roster, this); }
    }

    public sealed class VirtualHealth
    {
        private readonly List<object> _roster;
        private readonly object _person;
        public int Deaths;
        public bool RefuseDeath;
        public VirtualHealth(List<object> roster, object person) { _roster = roster; _person = person; }
        public void Kill(Gameplay.Units.SubtractionHpReason reason = Gameplay.Units.SubtractionHpReason.None)
        { if (!RefuseDeath && _roster.Remove(_person)) Deaths++; }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        {
            FieldInfo field = typeof(NetHorde).GetField(name, Hidden);
            if (!saved.ContainsKey(field)) saved[field] = field.GetValue(null);
            field.SetValue(null, value);
        };
        UnityEngine.Object[] oldScenes;
        Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        var oldSink = NetHorde.OnWaveSpawned;
        var builder = new Gameplay.Units.GroupBuilder();
        var virtuals = new Gameplay.Units.Enemy.VirtualGroupsController();
        var factory = new Gameplay.Units.Swarms.Swarm.Factory();
        var scene = new Zenject.SceneContext();
        scene.Container.Values[typeof(Gameplay.Units.GroupBuilder)] = builder;
        scene.Container.Values[typeof(Gameplay.Units.Enemy.VirtualGroupsController)] = virtuals;
        scene.Container.Values[typeof(Gameplay.Units.Swarms.Swarm.Factory)] = factory;
        try
        {
            Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache(); NetHorde.Reset(); NetGroups.Reset(); NetHorde.Bind();
            var drafts = new InfectedRegressionTests.Drafts();
            set("_groupsConfig", drafts);
            set("_getDraftByName", drafts.GetType().GetMethod("GetDraftByName"));
            set("_build", typeof(InfectedRegressionTests.Builder).GetMethod("Build"));
            set("_factoryInstance", factory);
            set("_swarmFactoryCreate", factory.GetType().GetMethod("Create"));
            set("_spawnerCreate", null);
            var wave = new WaveState { Id = "horde-damage" };
            wave.Groups.Add(new WaveGroup { HostGroupId = "virtual-a", Draft = "inf_human", Virtual = true, Members = 8, X = 40, Z = 60 });
            wave.Groups.Add(new WaveGroup { HostGroupId = "virtual-b", Draft = "inf_human", Virtual = true, Members = 5, X = 40, Z = 60 });
            Deliver(wave);
            var members = new List<VirtualMember>();
            foreach (var group in virtuals.Created)
            {
                int count = group.StubCharacters.Count; group.StubCharacters.Clear();
                for (int i = 0; i < count; i++)
                { var member = new VirtualMember(group.StubCharacters); members.Add(member); group.StubCharacters.Add(member); }
            }
            wave.Groups[0].Members = 3; wave.Groups[1].Members = 4;
            Deliver(wave);
            int deaths = Deaths(members);
            check("Horde contract: wire snapshots reconcile each damaged virtual group through native health deaths",
                virtuals.Created[0].StubCharacters.Count == 3 && virtuals.Created[1].StubCharacters.Count == 4
                && deaths == 6 && virtuals.Created.Count == 2 && factory.Created.Count == 1,
                "members=" + virtuals.Created[0].StubCharacters.Count + "," + virtuals.Created[1].StubCharacters.Count + " deaths=" + deaths);
            Deliver(wave);
            check("Horde contract: duplicate damage snapshots preserve virtual identities and do not kill survivors",
                Deaths(members) == 6 && virtuals.Created.Count == 2 && factory.Created[0].VirtualGroups.Count == 2,
                "deaths=" + Deaths(members) + " virtuals=" + virtuals.Created.Count);

            var blocked = (VirtualMember)virtuals.Created[0].StubCharacters[2];
            blocked.Health.RefuseDeath = true;
            wave.Groups[0].Members = 2;
            WaveGroup kept = wave.Groups[1]; wave.Groups.RemoveAt(1); Deliver(wave);
            check("Horde contract: a native death refusal keeps unrelated groups until the whole snapshot can apply",
                virtuals.Created[0].StubCharacters.Count == 3 && !virtuals.Created[1].Retired
                && factory.Created[0].VirtualGroups.Count == 2,
                "members=" + virtuals.Created[0].StubCharacters.Count + " remaining=" + factory.Created[0].VirtualGroups.Count);
            blocked.Health.RefuseDeath = false; wave.Groups.Add(kept); Deliver(wave);
            check("Horde contract: a subsequent snapshot recovers through the same native health path",
                virtuals.Created[0].StubCharacters.Count == 2 && virtuals.Created[1].StubCharacters.Count == 4
                && Deaths(members) == 7 && virtuals.Created.Count == 2,
                "deaths=" + Deaths(members) + " virtuals=" + virtuals.Created.Count);

            wave.Groups[0].Members = 0; Deliver(wave);
            check("Horde contract: a zero member group retires independently while its wave still has a survivor",
                virtuals.Created[0].Retired && !virtuals.Created[1].Retired
                && factory.Created[0].VirtualGroups.Count == 1,
                "remaining=" + factory.Created[0].VirtualGroups.Count);
            wave.Groups.Clear(); Deliver(wave); Deliver(wave);
            check("Horde contract: an empty wave snapshot retires all tracked groups and is idempotent",
                virtuals.Created[1].Retired && factory.Created[0].VirtualGroups.Count == 0 && !NetHorde.SeenWave(wave.Id),
                "remaining=" + factory.Created[0].VirtualGroups.Count);
        }
        finally
        {
            NetHorde.OnWaveSpawned = oldSink; NetHorde.Reset(); NetGroups.Reset();
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            if (oldScenes == null) Resources.All.Remove(typeof(Zenject.SceneContext));
            else Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }

    private static int Deaths(List<VirtualMember> members)
    { int result = 0; foreach (var member in members) result += member.Health.Deaths; return result; }
    private static void Deliver(WaveState wave)
    { NetHorde.ApplyWave(NetCmd.DecWave(NetCmd.EncWave(wave).Payload)); }

#if HORDE_CONTRACT_ENTRY
    public static int Main(string[] args)
    {
        int failed = 0, total = 0;
        Action<string, bool, string> check = (name, ok, detail) =>
        { total++; if (!ok) failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + " | " + detail); };
        ModPackLog.InitializeOnMainThread();
        typeof(Telemetry).GetField("_booted", Hidden).SetValue(null, true);
        typeof(Telemetry).GetField("_enabled", Hidden).SetValue(null, false);
        Run(check); FullAuditHordeNativeLifecycleRegressionTests.Run(check);
        FullAuditEntityLifecycleRegressionTests.Run(check);
        InfectedRegressionTests.Run(check); HordeVisibilityRegressionTests.Run(check);
        Console.WriteLine("HORDE CONTRACT: " + (failed == 0 ? "PASS" : "FAIL") + " (" + total + " checks, " + failed + " failures)");
        return failed == 0 ? 0 : 1;
    }
#endif
}
