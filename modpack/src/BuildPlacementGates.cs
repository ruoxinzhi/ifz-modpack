using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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
            int count = 0;
            count += Patch(_structure, "IsInValidPosition", null, "StructureRules");
            count += Patch(_structure, "IsInCorrectDistanceFromOtherStructures", null, "SpacingRules");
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
            Applied = count > 0;
            ModPackLog.Info("build freedom armed | individual gates=" + count);
            return count;
        }

        private static int Patch(Type type, string name, string postfix, string transpiler, string prefix = null)
        {
            if (type == null) return 0;
            MethodInfo method = type.GetMethod(name, Instance);
            if (method == null || method.IsAbstract) return 0;
            try
            {
                Harmony.Patch(method, Hook(prefix), Hook(postfix), Hook(transpiler));
                return 1;
            }
            catch (Exception e) { ModPackLog.Warn("build gate " + name + ": " + e.Message); return 0; }
        }

        private static HarmonyMethod Hook(string name)
        { return name == null ? null : new HarmonyMethod(typeof(BuildPlacementGates).GetMethod(name, Static)); }

        internal static void RemoveAll()
        {
            Harmony.UnpatchAll(HarmonyId);
            Applied = false; Overrides = 0; _s = null; _subject = null;
            _structure = _wall = _clay = null;
        }

        private static bool IsStructure(object validator)
        { return validator != null && _subject != null && _structure != null
                && _structure.IsInstanceOfType(_subject.GetValue(validator)); }

        private static bool Override(bool result, bool requested, bool replacement)
        {
            if (!requested || result == replacement) return result;
            Overrides++; return replacement;
        }

        internal static bool AdjustSlope(bool valid)
        { return Override(valid, _s != null && _s.IgnoreSlope, true); }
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

        private static void CollisionPostfix(object __instance, Collider c, ref bool __result)
        {
            if (!__result || !IsStructure(__instance) || _s == null) return;
            object subject = _subject.GetValue(__instance);
            bool wallObstacle = _s.IgnoreWallObstacles && _wall != null && _wall.IsInstanceOfType(subject);
            bool road = c != null && c.gameObject != null
                && ((c.gameObject.layer == _road && _road >= 0) || (c.gameObject.layer == _blockade && _blockade >= 0));
            __result = Override(__result, _s.IgnoreOverlap || (_s.IgnoreRoad && road) || wallObstacle, false);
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
            Rect outer = Map.RawBound, inner = boundingBox.AsRect();
            __result = inner.xMin >= outer.xMin && inner.xMax <= outer.xMax
                && inner.yMin >= outer.yMin && inner.yMax <= outer.yMax;
            return false;
        }

        private static IEnumerable<CodeInstruction> StructureRules(IEnumerable<CodeInstruction> instructions)
        { return WrapCalls(instructions, "IsTerrainSlopeValid", "AdjustSlope", 1); }
        private static IEnumerable<CodeInstruction> WallRules(IEnumerable<CodeInstruction> instructions)
        { return WrapCalls(instructions, new[] { "IsPositionColliding", "IsConstructionBlockedByOverlappingStructures" },
                "AdjustWallCollision", 4); }
        private static IEnumerable<CodeInstruction> CustomWaterRules(IEnumerable<CodeInstruction> instructions)
        { return WrapCalls(instructions, "IsWaterNode", "AdjustCustomWater", 1); }

        private static IEnumerable<CodeInstruction> WrapCalls(IEnumerable<CodeInstruction> instructions,
            string name, string wrapper, int expected)
        { return WrapCalls(instructions, new[] { name }, wrapper, expected); }

        private static IEnumerable<CodeInstruction> WrapCalls(IEnumerable<CodeInstruction> instructions,
            string[] names, string wrapper, int expected)
        {
            var result = new List<CodeInstruction>(); int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                result.Add(instruction);
                MethodInfo call = instruction.operand as MethodInfo;
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt)
                    || call == null || call.ReturnType != typeof(bool) || Array.IndexOf(names, call.Name) < 0) continue;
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
                result.Add(new CodeInstruction(OpCodes.Call, typeof(BuildPlacementGates).GetMethod("AdjustSpacingDistance", Static)));
                matches++;
            }
            if (matches != 1) throw new InvalidOperationException("native spacing gate changed");
            return result;
        }
    }
}
