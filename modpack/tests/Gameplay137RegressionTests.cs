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
        public static int PositionReads;
        private readonly Vector3 _position;
        public Vector3 Position { get { PositionReads++; return _position; } }
        public TestHealth Health { get; private set; }
        public TestCharacter(float x, float hp)
        { _position = new Vector3(x, 0f, 0f); Health = new TestHealth(hp); }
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

    private interface IVisualApplier { }
    private sealed class VisualApplier : IVisualApplier { }
    private struct VisualSettings { public float delay, duration, radius, damage; }
    private sealed class ExplosionQueue
    {
        public int Pending, Played;
        public VisualSettings Last;
        public void InvokeExplosions() { Played += Pending; Pending = 0; }
        public void CreateExplosion(Vector3 position, VisualSettings settings, IVisualApplier applier, bool outside)
        { Last = settings; Pending++; }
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
        float oldTime = Controllers.Time.TimeController.GameplayTime;
        bool oldPaused = Controllers.Time.TimeController.IsPaused;
        try
        {
            Controllers.Time.TimeController.GameplayTime = 10f;
            Controllers.Time.TimeController.IsPaused = false;
            cache["Gameplay.Units.Group"] = typeof(TestGroup);
            cache["Gameplay.Units.Enemy.GroupsController"] = typeof(TestGroupsController);
            cache["Gameplay.Units.SubtractionHpReason"] = typeof(TestHpReason);
            cache["Gameplay.Units.Combat.Projectiles.ExplosionsController"] = typeof(ExplosionQueue);
            cache["Gameplay.Units.Interfaces.EmptyDamageAreaApplier"] = typeof(VisualApplier);
            cache["Gameplay.Explosives.Explosions.ExplosionSettings"] = typeof(VisualSettings);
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
            var queue = new ExplosionQueue { Pending = 1 };
            resolved[typeof(ExplosionQueue)] = queue;
            resolvedAt[typeof(ExplosionQueue)] = Time.unscaledTime;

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
            bool pending = queue.Pending == 2 && queue.Played == 0
                && queue.Last.radius == 0.01f && queue.Last.damage == 0f;
            queue.InvokeExplosions();
            check("Mine visual: the game drains its shared explosion queue only during native LateUpdate",
                pending && queue.Pending == 0 && queue.Played == 2,
                "pending until native update=" + pending + " total played=" + queue.Played);

            hostile.Characters.Remove(atEdge);
            MinefieldControl.TryPlace(Vector3.zero, 10f, null);
            int fired = MinefieldControl.Tick(20f);
            check("Mine trigger: a group center and a dead member cannot set off a mine",
                fired == 0 && MinefieldControl.Mines.Count == 1 && outside.Health.Hp == 100f,
                "fired=" + fired + " outside=" + outside.Health.Hp);
            hostile.Position = new Vector3(MinefieldControl.Radius + 0.1f, 0f, 0f);
            var entering = new TestCharacter(MinefieldControl.Radius - 0.1f, 100f);
            hostile.Characters.Add(entering);
            fired = MinefieldControl.Tick(21f);
            check("Mine trigger: a living hostile entering ahead of its group sets off the mine",
                fired == 1 && entering.Health.Hp == 10f && outside.Health.Hp == 100f,
                "fired=" + fired + " inside=" + entering.Health.Hp + " outside=" + outside.Health.Hp);

            hostile.Characters.Clear();
            for (int i = 0; i < 1024; i++) hostile.Characters.Add(new TestCharacter(50f, 100f));
            for (int i = 0; i < MinefieldControl.MaxMines; i++)
                MinefieldControl.TryPlace(new Vector3(i, 0f, 0f), 22f, null);
            TestCharacter.PositionReads = 0;
            Controllers.Time.TimeController.GameplayTime = 25f;
            MinefieldPatches.Tick();
            check("Mine trigger: eight armed mines sample each of 1024 hostile positions only once per scan",
                TestCharacter.PositionReads == 1024 && MinefieldControl.Mines.Count == MinefieldControl.MaxMines,
                "positions=" + TestCharacter.PositionReads + " remaining=" + MinefieldControl.Mines.Count);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int tick = 0; tick < 8; tick++)
            {
                Controllers.Time.TimeController.GameplayTime += 0.5f;
                MinefieldPatches.Tick();
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            check("Mine trigger: a warmed scan avoids boxing each distant hostile position",
                bytes <= 8 * 4096 && TestCharacter.PositionReads == 9 * 1024,
                "scans=8 hostiles=1024 bytes=" + bytes);
            hostile.Characters.Clear();
            var loneHostile = new TestCharacter(3.5f, 50f);
            hostile.Characters.Add(loneHostile);
            Controllers.Time.TimeController.GameplayTime += 0.5f;
            MinefieldPatches.Tick();
            check("Mine trigger: one lethal hit leaves the other seven overlapping mines armed",
                loneHostile.Health.Hp == 0f && MinefieldControl.Mines.Count == MinefieldControl.MaxMines - 1,
                "remaining=" + MinefieldControl.Mines.Count);
        }
        catch (Exception error)
        {
            check("Gameplay 1.3.7: mine radius fixture reaches the production detonation path", false, error.ToString());
        }
        finally
        {
            MinefieldPatches.RemoveAll();
            Controllers.Time.TimeController.GameplayTime = oldTime;
            Controllers.Time.TimeController.IsPaused = oldPaused;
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
