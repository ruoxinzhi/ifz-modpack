using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Gameplay.Units.Interfaces;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    // Defence, searchlights and shooting ranges observe the entire sorted list, including ties.
    internal static class TargetSortOptimization
    {
        private const int Minimum = 32;
        private const int Maximum = 2048;

        internal static bool Supports(Guid game, Guid pathfinding, Guid runtime, Guid unity)
        {
            // This Mono uses the same ArraySortHelper<T>.IntrospectiveSort for both
            // List<T>.Sort(Comparison<T>) calls. Another runtime could reorder ties.
            if (runtime != new Guid("321eb2db-7c6d-43ea-8fc3-9b54eaca3452")
                || unity != new Guid("d1993386-0053-4ca6-95aa-83f0db43ef43")) return false;
            switch (game.ToString("D"))
            {
                case "fb25902d-0a41-4387-a6de-431cdbdac50b":
                    return pathfinding == new Guid("e8d6f1e5-43ad-48bb-a487-0536c59771b1");
                case "729c23ac-f153-4a1c-810f-517ce74b26ad":
                case "dd6b6b8f-af24-46c8-b2f6-ed05ca41cc41":
                case "bd42ef31-c451-43f5-bfc8-d5a684064bc1":
                    return pathfinding == new Guid("3069e76f-bad7-4bd7-b6af-5e0bf6cb2b1b");
                case "a491db2a-be93-48f6-8b87-f0bded90c450":
                    return pathfinding == new Guid("17dada7f-913a-428b-be55-dd73803e04a8");
                default:
                    return false;
            }
        }

#if !IFZ_OFFLINE_HARNESS
        internal static readonly NativeRewrite Hook = new NativeRewrite(target => HasDependencyConflict());
#endif

        internal static int Apply(Harmony owner)
        {
#if IFZ_OFFLINE_HARNESS
            return 0;
#else
            if (Hook.Target != null) return 0;
            try
            {
                var detector = Type.GetType("Gameplay.CollisionDetections.CollisionDetector, Ifz", false);
                var point = Type.GetType("Pathfinding.Int3, AstarPathfindingProject", false);
                if (detector == null || point == null || !Supports(detector.Module.ModuleVersionId,
                    point.Module.ModuleVersionId, typeof(List<>).Module.ModuleVersionId,
                    typeof(UnityEngine.Object).Module.ModuleVersionId)) return 0;
                var sort = detector.GetMethod("SortGroupsByDistance", new[] { typeof(Vector3) });
                if (sort == null || sort.ReturnType != typeof(void) || Harmony.GetPatchInfo(sort)?.Owners.Count > 0) return 0;
                _compare = detector.GetMethod("CompareGroupsByDistance", BindingFlags.NonPublic | BindingFlags.Instance);
                var ctor = point.GetConstructor(new[] { typeof(Vector3) });
                var subtract = point.GetMethod("op_Subtraction", new[] { point, point });
                var cost = point.GetMethod("get_costMagnitude");
                var unity = typeof(UnityEngine.Object);
                _dependencies = new MethodBase[] { _compare, ctor, subtract, cost, point.GetMethod("get_magnitude"),
                    typeof(Gameplay.Units.Group).GetMethod("get_Position"),
                    typeof(Utilities.Extensions.MonoBehaviourExtensions).GetMethod("IsNull", new[] { typeof(object) }),
                    unity.GetMethod("op_Equality"), AccessTools.Method(unity, "CompareBaseObjects"),
                    AccessTools.Method(unity, "IsNativeObjectAlive"), AccessTools.Method(unity, "GetCachedPtr"),
                    typeof(List<IGroup>).GetMethod("Sort", new[] { typeof(Comparison<IGroup>) }) };
                if (HasDependencyConflict()) return 0;
                _cost = BindCost(point, ctor, subtract, cost);
                _storage = BindStorage();
                var rewrite = typeof(TargetSortOptimization).GetMethod(nameof(Rewrite), BindingFlags.NonPublic | BindingFlags.Static);
                return Hook.Install(owner, sort, rewrite);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("Target sort optimization unavailable: " + e.Message);
                return 0;
            }
#endif
        }

#if !IFZ_OFFLINE_HARNESS
        private static MethodInfo _compare;
        private static MethodBase[] _dependencies;
        private static Func<Vector3, Vector3, int> _cost;
        private static Func<List<IGroup>, IGroup[]> _storage;
        private static readonly Func<IGroup, Vector3, int> Key = Distance;
        private static readonly ConditionalWeakTable<object, Comparison<IGroup>> Expected =
            new ConditionalWeakTable<object, Comparison<IGroup>>();
        private static readonly ConditionalWeakTable<object, Comparison<IGroup>>.CreateValueCallback Bind =
            detector => (Comparison<IGroup>)_compare.CreateDelegate(typeof(Comparison<IGroup>), detector);

        private static Func<Vector3, Vector3, int> BindCost(Type point, ConstructorInfo ctor, MethodInfo subtract, MethodInfo cost)
        {
            // (new Int3(origin) - new Int3(position)).costMagnitude, using the installed
            // game's fixed-point math without a hard dependency on AstarPathfindingProject.
            var method = new DynamicMethod("TargetCost", typeof(int), new[] { typeof(Vector3), typeof(Vector3) });
            var il = method.GetILGenerator();
            var delta = il.DeclareLocal(point);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Call, subtract);
            il.Emit(OpCodes.Stloc, delta);
            il.Emit(OpCodes.Ldloca, delta);
            il.Emit(OpCodes.Call, cost);
            il.Emit(OpCodes.Ret);
            return (Func<Vector3, Vector3, int>)method.CreateDelegate(typeof(Func<Vector3, Vector3, int>));
        }

        private static int Distance(IGroup group, Vector3 origin)
        {
            if (Utilities.Extensions.MonoBehaviourExtensions.IsNull(group)) return -1;
            return _cost(origin, group.Position);
        }

        internal static bool HasDependencyConflict()
        {
            // Even a zero-owner record is deserialized on every lookup. Once a helper
            // has patch history, use native sorting for the rest of this process.
            foreach (var method in _dependencies)
                if (method == null || Harmony.GetPatchInfo(method) != null) return true;
            return false;
        }

        private static bool TrySort(object detector, Vector3 origin, List<IGroup> groups, Comparison<IGroup> compare)
        {
            if (groups.Count > Maximum || compare == null || !ReferenceEquals(compare.Target, detector) || !Hook.Active()) return false;
            // Group is sealed and Position reads one field. VirtualGroup instead reads a Transform.
            for (int i = 0; i < groups.Count; i++) if (!(groups[i] is Gameplay.Units.Group)) return false;
            try
            {
                if (!Expected.GetValue(detector, Bind).Equals(compare)) return false;
            }
            catch (Exception) { Hook.Enabled = false; return false; }
            return TryRank(groups, origin, Key, _storage);
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod, ILGenerator generator)
        {
            if (!Hook.Begin(__originalMethod)) return instructions;
            var code = new List<CodeInstruction>(instructions);
            var original = PatchProcessor.GetOriginalInstructions(__originalMethod);
            if (code.Count != 9 || original.Count != 9
                || !code[7].Calls(typeof(List<IGroup>).GetMethod("Sort", new[] { typeof(Comparison<IGroup>) }))) return code;
            for (int i = 0; i < code.Count; i++)
                if (code[i].opcode != original[i].opcode || !Equals(code[i].operand, original[i].operand)
                    || code[i].labels.Count != 0 || code[i].blocks.Count != 0) return code;
            Label native = generator.DefineLabel(), done = generator.DefineLabel();
            code[3].labels.Add(native);
            code[8].labels.Add(done);
            // Keep the original _comparePosition assignment, and the original Sort on every fallback.
            code.InsertRange(3, new[] {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[4].operand),
                new CodeInstruction(OpCodes.Callvirt, typeof(List<IGroup>).GetMethod("get_Count")),
                new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)Minimum), new CodeInstruction(OpCodes.Blt_S, native),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[4].operand),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, code[6].operand),
                new CodeInstruction(OpCodes.Call, typeof(TargetSortOptimization).GetMethod(nameof(TrySort), BindingFlags.NonPublic | BindingFlags.Static)),
                new CodeInstruction(OpCodes.Brtrue_S, done) });
            return Hook.Woven(code);
        }
#endif

        private struct Ranked
        {
            internal IGroup Group;
            internal int Cost;
        }

        [ThreadStatic] private static List<Ranked> _scratch;
        private static readonly Comparison<Ranked> ByCost = (a, b) => a.Cost.CompareTo(b.Cost);

        internal static Func<List<IGroup>, IGroup[]> BindStorage()
        {
            var list = typeof(List<IGroup>);
            var method = new DynamicMethod("TargetStorage", typeof(IGroup[]), new[] { list }, list, true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, list.GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance));
            il.Emit(OpCodes.Ret);
            return (Func<List<IGroup>, IGroup[]>)method.CreateDelegate(typeof(Func<List<IGroup>, IGroup[]>));
        }

        internal static bool TryRank(List<IGroup> groups, Vector3 origin, Func<IGroup, Vector3, int> key,
            Func<List<IGroup>, IGroup[]> storage)
        {
            int count = groups.Count;
            if (count < Minimum || count > Maximum) return false;
            var ranked = _scratch ?? (_scratch = new List<Ranked>(count));
            if (ranked.Count != 0) return false;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var group = groups[i];
                    int cost = key(group, origin);
                    // Extreme coordinates can overflow Math.Abs in the native comparison.
                    if (cost < 0) return false;
                    ranked.Add(new Ranked { Group = group, Cost = cost });
                }
                ranked.Sort(ByCost);
                // No callback after this point. Match the single version increment in Mono's
                // List.Sort and keep the backing array and list already held by other modules.
                var items = storage(groups);
                groups[0] = ranked[0].Group;
                for (int i = 1; i < count; i++) items[i] = ranked[i].Group;
                return true;
            }
            finally { ranked.Clear(); }
        }
    }
}
