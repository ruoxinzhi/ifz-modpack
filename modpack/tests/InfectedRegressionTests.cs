using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

public static class InfectedRegressionTests
{
    public sealed class MirrorGroup : Gameplay.Units.Group
    {
        private bool _isVisible = true;
        public readonly List<object> People = new List<object>();
        public IReadOnlyList<object> Characters { get { return People; } }
        public bool HiddenAtCreation, ViewRangeUpdated;
        public bool IsVisible() { return _isVisible; }
        public void Show() { _isVisible = true; }
        public void UpdateViewRange(bool immediately) { ViewRangeUpdated = immediately; }
        public void MoveTo(Vector3 position) { }
    }

    public sealed class Drafts
    {
        public object GetDraftByName(string name) { return name == "inf_human" ? new object() : null; }
    }

    public class Builder
    {
        public int Built;
        private int _members;
        private bool _hidden;
        private Vector3 _position;
        public void Clear() { _members = 0; _hidden = false; }
        public void Hide() { _hidden = true; }
        public void SetCharactersCountToCreate(int count) { _members = count; }
        public void SetPosition(Vector3 position) { _position = position; }
        public MirrorGroup Build(object draft)
        {
            Built++;
            var group = new MirrorGroup { Id = "local-" + Built, Type = "inf_human",
                HiddenAtCreation = _hidden };
            group.transform.position = _position;
            for (int i = 0; i < _members; i++)
                group.People.Add(new HordeVisibilityRegressionTests.Character());
            return group;
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var saved = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        {
            FieldInfo field = typeof(NetHorde).GetField(name, flags);
            if (field == null) return;
            saved[field] = field.GetValue(null); field.SetValue(null, value);
        };
        UnityEngine.Object[] oldScenes;
        Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        var builder = new Gameplay.Units.GroupBuilder();
        var virtuals = new Gameplay.Units.Enemy.VirtualGroupsController();
        var factory = new Gameplay.Units.Swarms.Swarm.Factory();
        var scene = new Zenject.SceneContext();
        Action<WaveState> oldWaveSink = NetHorde.OnWaveSpawned;
        scene.Container.Values[typeof(Gameplay.Units.GroupBuilder)] = builder;
        scene.Container.Values[typeof(Gameplay.Units.Enemy.VirtualGroupsController)] = virtuals;
        scene.Container.Values[typeof(Gameplay.Units.Swarms.Swarm.Factory)] = factory;
        FieldInfo virtualFlag = typeof(WaveGroup).GetField("Virtual");
        var oldBases = NetBases.Export();
        var groupFields = new Dictionary<FieldInfo, object>();
        Action<string, object> setGroup = (name, value) =>
        {
            FieldInfo field = typeof(NetGroups).GetField(name, flags);
            groupFields[field] = field.GetValue(null); field.SetValue(null, value);
        };
        try
        {
            Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache(); NetGroups.Reset(); NetHorde.Reset(); NetHorde.Bind();
            set("_harmony", new HarmonyLib.Harmony("ifz.audit.infected-guest"));
            set("_suppress", true);
            var drafts = new Drafts();
            set("_groupsConfig", drafts);
            set("_getDraftByName", typeof(Drafts).GetMethod("GetDraftByName"));
            set("_build", typeof(Builder).GetMethod("Build"));
            set("_groupChars", typeof(MirrorGroup).GetProperty("Characters"));
            set("_groupCharacters", typeof(MirrorGroup).GetProperty("Characters"));
            set("_groupIsVisible", typeof(MirrorGroup).GetField("_isVisible", BindingFlags.NonPublic | BindingFlags.Instance));
            set("_groupShow", typeof(MirrorGroup).GetMethod("Show"));
            set("_characterGameObject", typeof(HordeVisibilityRegressionTests.Character).GetProperty("gameObject"));
            set("_characterView", typeof(HordeVisibilityRegressionTests.Character).GetProperty("View"));
            set("_viewGameObject", typeof(HordeVisibilityRegressionTests.View).GetProperty("gameObject"));
            set("_characterIsInsideEnterable", typeof(HordeVisibilityRegressionTests.Character).GetMethod("IsInsideEnterable"));
            set("_gameObjectActiveSelf", typeof(HordeVisibilityRegressionTests.ObjectState).GetProperty("activeSelf"));
            set("_gameObjectActiveInHierarchy", typeof(HordeVisibilityRegressionTests.ObjectState).GetProperty("activeInHierarchy"));
            set("_characterEnableObjectAndRenderer", typeof(HordeVisibilityRegressionTests.Character).GetMethod("EnableObjectAndRenderer"));
            set("_characterEnableObject", typeof(HordeVisibilityRegressionTests.Character).GetMethod("EnableObject"));
            set("_factoryInstance", factory);
            set("_swarmFactoryCreate", factory.GetType().GetMethod("Create"));
            set("_spawnerCreate", null);
            var wave = new WaveState { Id = "infected-lifecycle" };
            var pending = new WaveGroup { HostGroupId = "virtual-host-id", Draft = "inf_human",
                Members = 18, X = 100, Z = 200 };
            if (virtualFlag != null) virtualFlag.SetValue(pending, true);
            wave.Groups.Add(pending);
            WaveState decoded = NetCmd.DecWave(NetCmd.EncWave(wave).Payload);
            check("infected: wire preserves virtual and physical lifecycle",
                virtualFlag != null && (bool)virtualFlag.GetValue(decoded.Groups[0]),
                "an expedition wave must not become a second physical wave on receipt");
            NetHorde.ApplyWave(decoded);
            NetHorde.ApplyWave(decoded);
            check("infected: duplicate virtual wave creates one native virtual group and no bodies",
                virtuals.Created.Count == 1 && builder.Built == 0
                && virtuals.Created[0].transform.position.x == 100
                && virtuals.Created[0].StubCharacters.Count == 18
                && factory.Created[0].Movement.Teleports == 2,
                "preserve native expedition representation until the host materializes it");

            var real = new MirrorGroup { Id = "host-materialized", Type = "inf_human" };
            for (int i = 0; i < 18; i++) real.People.Add(new HordeVisibilityRegressionTests.Character());
            NetGroups.Register("host-materialized", real);
            wave.Groups.Clear();
            wave.Groups.Add(new WaveGroup { HostGroupId = "host-materialized", Draft = "inf_human",
                Members = 18, X = 101, Z = 202 });
            bool applied = NetHorde.ApplyWave(wave);
            NetHorde.ApplyWave(wave);
            check("infected: conversion reuses an existing network group and retires the virtual copy",
                applied && builder.Built == 0 && factory.Created.Count == 1
                && factory.Created[0].Groups.Count == 1
                && ReferenceEquals(factory.Created[0].Groups[0], real)
                && virtuals.Created.Count == 1 && virtuals.Created[0].Retired,
                "Groups can arrive before Wave; duplicate packets cannot duplicate infected");
            check("infected: diagnostics require a received wave with visible native groups",
                NetHorde.ReceivedWaves > 0 && NetHorde.VisibleGroups > 0
                && NetHorde.InvisibleGroups == 0 && NetHorde.DiagnosticHealthy,
                "received=" + NetHorde.ReceivedWaves + " visible=" + NetHorde.VisibleGroups
                + " invisible=" + NetHorde.InvisibleGroups + " healthy=" + NetHorde.DiagnosticHealthy);

            wave.Groups.Add(new WaveGroup { HostGroupId = "materialized-later", Draft = "inf_human",
                Members = 7, X = 110, Z = 210 });
            NetHorde.ApplyWave(wave);
            NetHorde.ApplyWave(wave);
            var created = NetGroups.ByHostId("materialized-later") as MirrorGroup;
            check("infected: one wave accepts later physical groups with native visibility initialization",
                created != null && !created.HiddenAtCreation && created.ViewRangeUpdated
                && builder.Built == 1 && factory.Created[0].Groups.Count == 2,
                "first wave packet cannot permanently suppress the later conversion packets");

            NetBases.Register("infected-target-hq", "p1", 0, 0, new object());
            wave.Groups[0].TargetOwner = "p1";
            NetHorde.ApplyWave(wave);
            check("infected: native Add cannot overwrite the host's target base",
                ReferenceEquals(real.TargetHandler.LastTarget, NetBases.Of("p1").Structure),
                "SetTarget has three native parameters and must run after Swarm.Add");

            setGroup("_bound", true);
            setGroup("_build", typeof(Builder).GetMethod("Build"));
            setGroup("_groupsConfig", drafts);
            setGroup("_getDraftByName", typeof(Drafts).GetMethod("GetDraftByName"));
            setGroup("_characters", typeof(MirrorGroup).GetProperty("Characters"));
            setGroup("_moveTo", typeof(MirrorGroup).GetMethod("MoveTo"));
            var groupState = new GroupState { Id = "snapshot-first", Draft = "inf_human",
                Members = 4, X = 120, Z = 220 };
            NetGroups.Apply(new List<GroupState> { groupState });
            var fromSnapshot = NetGroups.ByHostId("snapshot-first") as MirrorGroup;
            check("infected: high-rate group snapshots initialize the native visibility path too",
                fromSnapshot != null && !fromSnapshot.HiddenAtCreation && fromSnapshot.ViewRangeUpdated,
                "the Groups channel must not bypass the renderer and view-range initialization");

            var spawner = new Gameplay.Units.Spawning.SwarmSpawner();
            scene.Container.Values[spawner.GetType()] = spawner;
            spawner.StubSwarms.Add(factory.Created[0]);
            GameBridge.ClearResolveCache();
            List<WaveState> late = NetHorde.Collect();
            check("infected: late join baseline includes existing native waves",
                late.Count == 1 && late[0].Id == "infected-lifecycle",
                "event-created and existing waves do not depend on SpawnSwarm postfix");
            NetHorde.Collect(true);
            spawner.StubSwarms.Clear();
            List<WaveState> retired = NetHorde.Collect(true);
            check("infected: a removed native wave sends one retirement snapshot",
                retired.Count == 1 && retired[0].Groups.Count == 0
                && NetHorde.Collect(true).Count == 0,
                "remote infected cannot remain forever after their host wave disappears");

            NetHorde.Reset();
            spawner.StubSwarms.Add(factory.Created[0]);
            List<WaveState> baseline = NetHorde.Collect();
            spawner.StubSwarms.Clear();
            List<WaveState> earlyRetirement = NetHorde.Collect(true);
            check("infected: a wave removed before the first periodic broadcast still retires",
                baseline.Count == 1 && earlyRetirement.Count == 1
                && earlyRetirement[0].Groups.Count == 0,
                "the late-join baseline counts as a previously sent wave");

            NetHorde.Reset();
            int immediateReports = 0;
            NetHorde.OnWaveSpawned = delegate { immediateReports++; };
            var immediateGroup = new MirrorGroup { Id = "reported-before-sweep", Type = "inf_human" };
            for (int i = 0; i < 5; i++) immediateGroup.People.Add(new HordeVisibilityRegressionTests.Character());
            factory.Created[0].Add(immediateGroup);
            NetHorde.Report(factory.Created[0]);
            spawner.StubSwarms.Clear();
            List<WaveState> reportedRetirement = NetHorde.Collect(true);
            check("infected: an immediately reported wave remains eligible for retirement",
                immediateReports == 1 && reportedRetirement.Count == 1
                && reportedRetirement[0].Groups.Count == 0,
                "reports=" + immediateReports + " groups=" + factory.Created[0].Groups.Count
                + " retired=" + reportedRetirement.Count + " id=" + factory.Created[0].Id);
            NetHorde.OnWaveSpawned = null;

            var mixed = new WaveState { Id = "mixed-late-join" };
            mixed.Groups.Add(new WaveGroup { HostGroupId = "mixed-physical", Draft = "inf_human", Members = 3 });
            mixed.Groups.Add(pending);
            NetHorde.ApplyWave(mixed);
            var mixedSwarm = factory.Created[factory.Created.Count - 1];
            check("infected: late join during conversion attaches virtual groups before physical groups",
                mixedSwarm.Groups.Count == 1 && mixedSwarm.VirtualGroups.Count == 1,
                "the native Add(VirtualGroup) rejects groups once any physical group is attached");
        }
        finally
        {
            NetHorde.OnWaveSpawned = oldWaveSink;
            NetHorde.Reset(); NetGroups.Reset();
            NetBases.Import(oldBases);
            foreach (var value in groupFields) value.Key.SetValue(null, value.Value);
            foreach (var value in saved) value.Key.SetValue(null, value.Value);
            if (oldScenes == null) Resources.All.Remove(typeof(Zenject.SceneContext));
            else Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }
}

namespace Gameplay.Units
{
    public sealed class GroupBuilder : InfectedRegressionTests.Builder { }
}

namespace Gameplay.Units.Enemy
{
    public sealed class VirtualGroupsController
    {
        public readonly List<Gameplay.Units.Virtual.VirtualGroup> Created =
            new List<Gameplay.Units.Virtual.VirtualGroup>();
public Gameplay.Units.Virtual.VirtualGroup Get(string id)
{
return Created.Find(group => group != null && group.ID == id);
}
        public Gameplay.Units.Virtual.VirtualGroup Create(object draft, int size)
        {
            var group = new Gameplay.Units.Virtual.VirtualGroup { ID = "local-virtual-" + Created.Count };
            for (int i = 0; i < size; i++) group.StubCharacters.Add(new object());
            Created.Add(group); return group;
        }
    }
}
