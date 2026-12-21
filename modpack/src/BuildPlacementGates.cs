using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Gameplay.ObjectOnMap;
using HarmonyLib;
using MapEssentials;
using UnityEngine;
using Utilities.ValueTypes;

namespace IFZ.ModPack
{
    // Modify individual native decisions; never turn a short-circuited aggregate into success.
    internal static class BuildPlacementGates
    {
        private const string HarmonyId = "ifz.modpack.build";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private static BuildSection _s;
        private static FieldInfo _subject;
        private static Type _structure, _wall, _clay;
        private static int _road = -1, _blockade = -1;
        // NPC validation runs after a coroutine yield; retain identity without retaining the farm.
        private static readonly ConditionalWeakTable<object, object> NpcFarms = new ConditionalWeakTable<object, object>();
        private static readonly object NpcFarmMarker = new object();
        public static bool Applied { get; private set; }
        public static int Overrides { get; private set; }

        internal static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled || cfg.Build == null || !cfg.Build.Enabled) return 0;
            _s = cfg.Build;
            _road = LayerMask.NameToLayer("Road"); _blockade = LayerMask.NameToLayer("Blockade");
            _structure = ReflectionUtil.FindType("Gameplay.Rebuilding.ValidatableStructure");
            _wall = ReflectionUtil.FindType("Gameplay.Rebuilding.Walls.Wall");
            _clay = ReflectionUtil.FindType("Gameplay.Rebuilding.Farmlands.ClayPit");
            Type validator = ReflectionUtil.FindType("Gameplay.ObjectOnMap.MapObjectValidator");
            _subject = validator == null ? null : validator.GetField("_subject", Instance);
            int count = Patch(ReflectionUtil.FindType("NpcZoneController"), "MeasurePlaceForFarm", "NpcFarmPostfix", null);
            if (count == 0)
            {
                ModPackLog.Warn("build freedom unavailable: NPC placement isolation hook missing");
                RemoveAll(); return 0;
            }
            count += Patch(_structure, "IsInValidPosition", null, "StructureRules");
            count += Patch(_structure, "IsInCorrectDistanceFromOtherStructures", null, "SpacingRules");
            count += Patch(ReflectionUtil.FindType("Gameplay.Rebuilding.Farmlands.AreaStructure"),
                "IsInValidPosition", null, "AreaRoadRules");
            count += Patch(validator, "IsBlockingConstruction", "CollisionPostfix", null);
            count += Patch(validator, "IsInWater", "DeepWaterPostfix", null);
            count += Patch(validator, "IsOnWater", "WaterPostfix", null);
            count += Patch(validator, "IsInsideBuilding", "InsidePostfix", null);
            count += Patch(validator, "IsInMapBound", null, null, "MapBoundPrefix");
            Type custom = ReflectionUtil.FindType("Gameplay.Rebuilding.CustomBuildings.CustomBuildingData");
            count += Patch(custom, "TestIsValid", null, "CustomCollisionRules");
            count += Patch(custom, "IsSlopeCorrect", "SlopePostfix", null);
            count += Patch(custom, "ArePointsOnGround", null, "CustomWaterRules");
            count += Patch(custom, "FilterWaterTag", null, "CustomWaterRules");
            Type wallConstructor = ReflectionUtil.FindType("Gameplay.Rebuilding.Walls.WallConstructor");
            count += Patch(wallConstructor, "IsValid", null, "WallRules");
            Type fisherman = ReflectionUtil.FindType("Gameplay.ObjectOnMap.FishermanValidator");
            count += Patch(fisherman, "IsBlockingConstruction", "FisherCollisionPostfix", null);
            count += Patch(fisherman, "IsInMapBound", null, null, "FisherMapBoundPrefix");
            count += Patch(fisherman, "IsOnWater", "FisherWaterPostfix", null);
            count += Patch(fisherman, "IsWaterAreaOnWater", "FisherWaterAreaPostfix", null);
            Applied = count > 0;
            ModPackLog.Info("build freedom armed | individual gates=" + count);
            return count;
        }

        private static int Patch(Type type, string name, string postfix, string transpiler, string prefix = null)
        {
            if (type == null) return 0;
            var candidates = new List<MethodInfo>();
            foreach (MethodInfo method in type.GetMethods(Instance))
                if (method.Name == name && method.DeclaringType == type
                    && !method.IsAbstract && !method.ContainsGenericParameters)
                    candidates.Add(method);
            if (type.Name == "WallConstructor" && name == "IsValid" && candidates.Count > 1)
            {
                MethodInfo current = candidates.Find(method =>
                {
                    ParameterInfo[] parameters = method.GetParameters();
                    return parameters.Length == 1 && parameters[0].IsOut
                        && parameters[0].ParameterType.IsByRef
                        && parameters[0].ParameterType.GetElementType()?.FullName == "Gameplay.Rebuilding.BuildBlockReason";
                });
                MethodInfo chosen = current ?? candidates.Find(method => method.GetParameters().Length == 0);
                candidates.Clear();
                if (chosen != null) candidates.Add(chosen);
            }
            int applied = 0;
            Exception last = null;
            foreach (MethodInfo method in candidates)
            {
                try
                {
                    Harmony.Patch(method, Hook(prefix), Hook(postfix), Hook(transpiler));
                    applied++;
                }
                catch (Exception e) { last = e; }
            }
            // The current WallConstructor exposes both IsValid() and a private
            // IsValid(out BuildBlockReason). Only the latter retains the four
            // native collision calls, so test each overload rather than letting
            // GetMethod throw AmbiguousMatchException and roll back the whole layer.
            if (applied == 0 && last != null)
                ModPackLog.Warn("build gate " + name + ": " + last.Message);
            return applied;
        }

        private static HarmonyMethod Hook(string name)
        { return name == null ? null : new HarmonyMethod(typeof(BuildPlacementGates).GetMethod(name, Static)); }

        internal static void RemoveAll()
        {
            Harmony.UnpatchAll(HarmonyId);
            Applied = false; Overrides = 0; _s = null; _subject = null;
            _structure = _wall = _clay = null;
        }

        private static void NpcFarmPostfix(object __result)
        { if (__result != null) NpcFarms.GetValue(__result, ignored => NpcFarmMarker); }

        private static bool IsEligibleStructure(object subject)
        {
            object marker;
            return subject != null && _structure != null && _structure.IsInstanceOfType(subject)
                && !NpcFarms.TryGetValue(subject, out marker);
        }

        private static bool IsStructure(object validator)
        { return validator != null && _subject != null && IsEligibleStructure(_subject.GetValue(validator)); }

        private static bool Override(bool result, bool requested, bool replacement)
        {
            if (!requested || result == replacement) return result;
            Overrides++; return replacement;
        }

        internal static bool AdjustSlope(bool valid)
        { return Override(valid, _s != null && _s.IgnoreSlope, true); }
        internal static bool AdjustStructureSlope(bool valid, object subject)
        { return IsEligibleStructure(subject) ? AdjustSlope(valid) : valid; }
        internal static bool AdjustCustomCollision(bool blocked)
        { return Override(blocked, _s != null && _s.IgnoreOverlap, false); }
        internal static bool AdjustCustomWater(bool blocked)
        { return Override(blocked, _s != null && _s.IgnoreWater, false); }
        internal static bool AdjustWallCollision(bool blocked)
        { return Override(blocked, _s != null && _s.IgnoreWallObstacles, false); }
        private static void SlopePostfix(ref bool __result) { __result = AdjustSlope(__result); }

        internal static float AdjustSpacingDistance(float distance, object other)
        {
            if (_s == null || other == null) return distance;
            bool depleted = _clay != null && _clay.IsInstanceOfType(other)
                && object.Equals(GameBridge.Member(other, "IsDeconstructing"), true)
                && object.Equals(GameBridge.Member(GameBridge.Member(other, "DeconstructWork"), "IsDone"), true);
            if (!(depleted ? _s.IgnoreResourceDepleted : _s.IgnoreMinDistance)) return distance;
            Overrides++;
            return float.PositiveInfinity;
        }

        internal static float AdjustStructureSpacing(float distance, object other, object subject)
        { return IsEligibleStructure(subject) ? AdjustSpacingDistance(distance, other) : distance; }

        internal static float AdjustAreaRoadDistance(float distance, object subject)
        {
            if (_s == null || !_s.IgnoreRoad || !IsEligibleStructure(subject)) return distance;
            Overrides++; return float.PositiveInfinity;
        }

        private static bool IgnoreCollider(Collider c)
        {
            bool road = c != null && c.gameObject != null
                && ((c.gameObject.layer == _road && _road >= 0) || (c.gameObject.layer == _blockade && _blockade >= 0));
            return _s != null && (_s.IgnoreOverlap || (_s.IgnoreRoad && road));
        }

        private static void CollisionPostfix(object __instance, Collider c, ref bool __result)
        {
            if (!__result || !IsStructure(__instance) || _s == null) return;
            object subject = _subject.GetValue(__instance);
            bool wallObstacle = _s.IgnoreWallObstacles && _wall != null && _wall.IsInstanceOfType(subject);
            __result = Override(__result, IgnoreCollider(c) || wallObstacle, false);
        }
        private static void DeepWaterPostfix(object __instance, ref bool __result)
        { if (IsStructure(__instance)) __result = Override(__result, _s != null && _s.IgnoreWater && _s.IgnoreDeepWater, false); }
        private static void WaterPostfix(object __instance, ref bool __result)
        { if (IsStructure(__instance)) __result = Override(__result, _s != null && _s.IgnoreWater, false); }
        private static void InsidePostfix(object __instance, ref bool __result)
        { if (IsStructure(__instance)) __result = Override(__result, _s != null && _s.IgnoreInsideBuilding, false); }

        internal static bool MapBoundPrefix(object __instance, BoundingBox boundingBox, ref bool __result)
        {
            if (_s == null || !_s.RaiseMapBound || !IsStructure(__instance)) return true;
            __result = RawMapContains(boundingBox);
            return false;
        }

        private static bool RawMapContains(BoundingBox boundingBox)
        {
            Rect outer = Map.RawBound, inner = boundingBox.AsRect();
            return inner.xMin >= outer.xMin && inner.xMax <= outer.xMax
                && inner.yMin >= outer.yMin && inner.yMax <= outer.yMax;
        }

        // FishermanValidator has no shared MapObjectValidator path. Its aggregate status merges
        // collision and out-of-map failures, so change each underlying decision independently.
        private static void FisherCollisionPostfix(Collider c, ref bool __result)
        { __result = Override(__result, IgnoreCollider(c), false); }
        private static void FisherWaterPostfix(ref bool __result)
        { __result = Override(__result, _s != null && _s.IgnoreWater, false); }
        private static void FisherWaterAreaPostfix(ref bool __result)
        { __result = Override(__result, _s != null && _s.IgnoreWater, true); }
        private static bool FisherMapBoundPrefix(BoundingBox boundingBox, ref bool __result)
        {
            if (_s == null || !_s.RaiseMapBound) return true;
            __result = RawMapContains(boundingBox); return false;
        }

        private static IEnumerable<CodeInstruction> StructureRules(IEnumerable<CodeInstruction> instructions)
        { return WrapCalls(instructions, "IsTerrainSlopeValid", "AdjustStructureSlope", 1, true); }
        private static IEnumerable<CodeInstruction> WallRules(IEnumerable<CodeInstruction> instructions)
        { return WrapCalls(instructions, new[] { "IsPositionColliding", "IsConstructionBlockedByOverlappingStructures" },
                "AdjustWallCollision", 4); }
        private static IEnumerable<CodeInstruction> CustomWaterRules(IEnumerable<CodeInstruction> instructions)
        { return WrapCalls(instructions, "IsWaterNode", "AdjustCustomWater", 1); }

        private static IEnumerable<CodeInstruction> WrapCalls(IEnumerable<CodeInstruction> instructions,
            string name, string wrapper, int expected, bool withSubject = false)
        { return WrapCalls(instructions, new[] { name }, wrapper, expected, withSubject); }

        private static IEnumerable<CodeInstruction> WrapCalls(IEnumerable<CodeInstruction> instructions,
            string[] names, string wrapper, int expected, bool withSubject = false)
        {
            var result = new List<CodeInstruction>(); int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                result.Add(instruction);
                MethodInfo call = instruction.operand as MethodInfo;
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt)
                    || call == null || call.ReturnType != typeof(bool) || Array.IndexOf(names, call.Name) < 0) continue;
                if (withSubject) result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Call, typeof(BuildPlacementGates).GetMethod(wrapper, Static)));
                matches++;
            }
            if (matches != expected) throw new InvalidOperationException("native build gate changed: " + wrapper + " matches=" + matches);
            return result;
        }

        private static IEnumerable<CodeInstruction> CustomCollisionRules(IEnumerable<CodeInstruction> instructions)
        {
            var result = new List<CodeInstruction>(); int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                result.Add(instruction);
                FieldInfo field = instruction.operand as FieldInfo;
                if (instruction.opcode != OpCodes.Ldfld || field == null || field.Name != "_areAnyObjectColliding"
                    || field.FieldType != typeof(bool)) continue;
                result.Add(new CodeInstruction(OpCodes.Call, typeof(BuildPlacementGates).GetMethod("AdjustCustomCollision", Static)));
                matches++;
            }
            if (matches != 1) throw new InvalidOperationException("native custom collision gate changed");
            return result;
        }

        private static IEnumerable<CodeInstruction> SpacingRules(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            MethodBody body = __originalMethod.GetMethodBody(); int local = -1;
            foreach (LocalVariableInfo candidate in body.LocalVariables)
                if (candidate.LocalType.FullName == "Gameplay.Rebuilding.Structure")
                { if (local >= 0) throw new InvalidOperationException("ambiguous spacing structure"); local = candidate.LocalIndex; }
            if (local < 0) throw new InvalidOperationException("native spacing structure unavailable");
            var result = new List<CodeInstruction>(); int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                result.Add(instruction);
                MethodInfo call = instruction.operand as MethodInfo;
                if (instruction.opcode != OpCodes.Call || call == null || call.DeclaringType != typeof(Vector3)
                    || call.Name != "Distance" || call.ReturnType != typeof(float)) continue;
                result.Add(new CodeInstruction(OpCodes.Ldloc, (short)local));
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Call, typeof(BuildPlacementGates).GetMethod("AdjustStructureSpacing", Static)));
                matches++;
            }
            if (matches != 1) throw new InvalidOperationException("native spacing gate changed");
            return result;
        }

        private static IEnumerable<CodeInstruction> AreaRoadRules(IEnumerable<CodeInstruction> instructions)
        {
            var result = new List<CodeInstruction>(); int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                result.Add(instruction);
                MethodInfo call = instruction.operand as MethodInfo;
                if (instruction.opcode != OpCodes.Call || call == null || call.DeclaringType != typeof(Vector3)
                    || call.Name != "Distance" || call.ReturnType != typeof(float)) continue;
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Call, typeof(BuildPlacementGates).GetMethod("AdjustAreaRoadDistance", Static)));
                matches++;
            }
            if (matches != 1) throw new InvalidOperationException("native area road gate changed");
            return result;
        }
    }
}
