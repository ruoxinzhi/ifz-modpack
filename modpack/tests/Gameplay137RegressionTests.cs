using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class Gameplay137RegressionTests
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private enum TestFraction { Player }
    private enum TestRelation { Hostile }
    private enum TestHpReason { Enemy }

    private sealed class TestAffiliation
    {
        public TestRelation Get(TestFraction fraction) { return TestRelation.Hostile; }
    }

    private sealed class TestHealth
    {
        public float Hp { get; private set; }
        public TestHealth(float hp) { Hp = hp; }
        public void SubtractHp(float amount, TestHpReason reason, object weapon, bool armor)
        { Hp = Math.Max(0f, Hp - amount); }
    }

    private sealed class TestCharacter
    {
        public Vector3 Position { get; set; }
        public TestHealth Health { get; private set; }
        public TestCharacter(float x, float hp)
        { Position = new Vector3(x, 0f, 0f); Health = new TestHealth(hp); }
    }

    private sealed class TestGroup
    {
        public Vector3 Position { get; set; } = Vector3.zero;
        public List<TestCharacter> Characters { get; private set; } = new List<TestCharacter>();
        public TestAffiliation AffiliationProvider { get; private set; } = new TestAffiliation();
        public bool IsEmpty() { return Characters.Count == 0; }
    }

    private sealed class TestGroupsController
    {
        public List<TestGroup> Groups { get; private set; } = new List<TestGroup>();
    }

    public static void Run(Action<string, bool, string> check)
    {
        FieldInfo typeCache = typeof(ReflectionUtil).GetField("Resolved", Static);
        var cache = (Dictionary<string, Type>)typeCache.GetValue(null);
        var previousTypes = new Dictionary<string, Type>(cache);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Static);
        object previousAssemblyCount = assemblyCount.GetValue(null);
        FieldInfo resolvedField = typeof(GameBridge).GetField("Resolved", Static);
        FieldInfo resolvedAtField = typeof(GameBridge).GetField("ResolvedAt", Static);
        var resolved = (Dictionary<Type, object>)resolvedField.GetValue(null);
        var resolvedAt = (Dictionary<Type, float>)resolvedAtField.GetValue(null);
        var previousResolved = new Dictionary<Type, object>(resolved);
        var previousResolvedAt = new Dictionary<Type, float>(resolvedAt);
        var previousResources = UnityEngine.Resources.All.ToArray();
        try
        {
            cache["Gameplay.Units.Group"] = typeof(TestGroup);
            cache["Gameplay.Units.Enemy.GroupsController"] = typeof(TestGroupsController);
            cache["Gameplay.Units.SubtractionHpReason"] = typeof(TestHpReason);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);

            var hostile = new TestGroup();
            var inside = new TestCharacter(1f, 50f);
            var atEdge = new TestCharacter(MinefieldControl.Radius, 100f);
            var outside = new TestCharacter(MinefieldControl.Radius + 0.1f, 100f);
            hostile.Characters.Add(inside);
            hostile.Characters.Add(atEdge);
            hostile.Characters.Add(outside);
            var groups = new TestGroupsController();
            groups.Groups.Add(hostile);
            UnityEngine.Resources.All.Clear();
            GameBridge.ClearResolveCache();
            GameBridge.Reset();

            int applied = MinefieldPatches.Apply(new ModPackConfig { Enabled = true, Minefield = new MinefieldSection { Enabled = true } });
            resolved[typeof(TestGroupsController)] = groups;
            resolvedAt[typeof(TestGroupsController)] = UnityEngine.Time.unscaledTime;
            string placementError = MinefieldControl.TryPlace(Vector3.zero, 0f, null);
            object controller = GameBridge.Resolve("Gameplay.Units.Enemy.GroupsController");
            check("Gameplay 1.3.7: native mine bindings and hostile encounter are available",
                applied > 0 && placementError == null && ReferenceEquals(controller, groups),
                "applied=" + applied + " placement=" + placementError + " controller="
                    + (controller == null ? "null" : controller.GetType().Name) + " mines=" + MinefieldControl.Mines.Count);
            MinefieldPatches.Tick();

            check("Gameplay 1.3.7: mine blast damages only hostile group members inside the mine radius",
                inside.Health.Hp == 0f && atEdge.Health.Hp == 10f && outside.Health.Hp == 100f
                    && MinefieldControl.Detonations == 1 && MinefieldControl.Kills == 1,
                "inside=" + inside.Health.Hp + " edge=" + atEdge.Health.Hp + " outside=" + outside.Health.Hp
                    + " detonations=" + MinefieldControl.Detonations + " kills=" + MinefieldControl.Kills);
        }
        catch (Exception error)
        {
            check("Gameplay 1.3.7: mine radius fixture reaches the production detonation path", false, error.ToString());
        }
        finally
        {
            MinefieldPatches.RemoveAll();
            GameBridge.ClearResolveCache(); GameBridge.Reset();
            resolved.Clear(); foreach (var pair in previousResolved) resolved[pair.Key] = pair.Value;
            resolvedAt.Clear(); foreach (var pair in previousResolvedAt) resolvedAt[pair.Key] = pair.Value;
            UnityEngine.Resources.All.Clear();
            foreach (var pair in previousResources) UnityEngine.Resources.All[pair.Key] = pair.Value;
            cache.Clear(); foreach (var pair in previousTypes) cache[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, previousAssemblyCount);
        }
    }

}
