using System;
using System.Reflection;
using Gameplay.ObjectOnMap;
using Gameplay.Rebuilding;
using Gameplay.Rebuilding.CustomBuildings;
using Gameplay.Rebuilding.Walls;
using HarmonyLib;
using MapEssentials;
using UnityEngine;
using Utilities.ValueTypes;

namespace IFZ.ModPack
{
    /// <summary>
    /// Build freedom layer.
    ///
    /// Vanilla gates placement through two stacked validators:
    ///   ValidatableStructure.IsInValidPosition  -> slope, distance-to-other, then
    ///   MapObjectValidator.IsInValidPosition    -> overlap, map bound, water, inside-building
    /// plus CustomBuildingData.TestIsValid for hand-drawn buildings and WallConstructor.IsValid
    /// for wall runs.
    ///
    /// Every rule is one of two kinds:
    ///   DESIGN  - purely a balance decision (slope, spacing, depleted clay pit). Lifting it
    ///             costs nothing at runtime; the structure still sits on real ground with a
    ///             real NavMesh.
    ///   PHYSICAL- the engine relies on it (water has no walkable nodes, roads carry the road
    ///             graph, overlapping colliders break enter/exit and pathing). These stay off
    ///             unless the player explicitly opts in.
    ///
    /// Only structure placement is touched. Tree planting (Tree.IsInValidPosition), NPC zone
    /// setup (NpcZoneController -> AreaStructure) and predefined buildings keep vanilla rules,
    /// so the world does not grow buildings in the sea by itself.
    /// </summary>
    [Serializable]
    public class BuildSection
    {
        public bool Enabled = true;

        // ---- design limits: safe, on by default -------------------------------
        public bool IgnoreSlope = true;
        public bool IgnoreMinDistance = true;
        public bool IgnoreResourceDepleted = true;
        /// <summary>Map.Bound is RawBound shrunk to 95%; this restores the outer 2.5% ring.</summary>
        public bool RaiseMapBound = true;

        // ---- physical limits: opt-in only ------------------------------------
        public bool IgnoreRoad = false;
        public bool IgnoreWater = false;
        /// <summary>
        /// 0.26.10 added a physics check for real water bodies (MapObjectValidator.IsInWater,
        /// LayersUtils.WaterMask) on top of the old "water area on the ground" test, and both
        /// report the same InWater reason. IgnoreWater keeps its old meaning - shallow/marked
        /// water ground - and this separate switch is needed to also build on open water.
        /// </summary>
        public bool IgnoreDeepWater = false;
        public bool IgnoreInsideBuilding = false;
        public bool IgnoreOverlap = false;
        public bool IgnoreWallObstacles = false;
    }

    /// <summary>Pure decision table, kept free of Unity types so the offline harness can assert it.</summary>
    public static class BuildFreedomMath
    {
        /// <summary>Reasons raised by ValidatableStructure itself (before the shared validator).</summary>
        public static bool AllowForStructure(BuildBlockReason reason, BuildSection s)
        {
            if (s == null || !s.Enabled) return false;
            switch (reason)
            {
                case BuildBlockReason.InvalidSlope: return s.IgnoreSlope;
                case BuildBlockReason.TooCloseToOther: return s.IgnoreMinDistance;
                case BuildBlockReason.ResourceDepleted: return s.IgnoreResourceDepleted;
                default: return false; // overlap/water/inside/bounds belong to the validator hook
            }
        }

        /// <summary>
        /// Reasons raised by the shared MapObjectValidator. OutsideOfMap is handled by the
        /// bound prefix instead - letting it through here would place objects with no terrain.
        /// </summary>
        public static bool AllowForValidator(BuildBlockReason reason, bool isStructure, bool roadOnly, BuildSection s)
        {
            if (s == null || !s.Enabled || !isStructure) return false;
            switch (reason)
            {
                case BuildBlockReason.OnRoad: return s.IgnoreRoad;
                case BuildBlockReason.InWater:
                case BuildBlockReason.WaterAreaOnGround: return s.IgnoreWater;
                case BuildBlockReason.InsideBuilding: return s.IgnoreInsideBuilding;
                case BuildBlockReason.OverlappingOther:
                    // With only roads under the footprint the structure still has solid ground,
                    // so IgnoreRoad alone is enough; mixing in a building needs IgnoreOverlap.
                    return s.IgnoreOverlap || (s.IgnoreRoad && roadOnly);
                default: return false;
            }
        }

        /// <summary>
        /// Second gate for an InWater verdict that AllowForValidator already let through:
        /// open water (the 0.26.10 physics check) needs IgnoreDeepWater as well.
        /// </summary>
        public static bool AllowWater(bool openWater, BuildSection s)
        {
            if (s == null || !s.Enabled || !s.IgnoreWater) return false;
            return !openWater || s.IgnoreDeepWater;
        }

        public static bool AllowWall(bool valid, BuildSection s)
        {
            return !valid && s != null && s.Enabled && s.IgnoreWallObstacles;
        }

        public static bool AllowCustomShape(string reasonName, BuildSection s)
        {
            if (s == null || !s.Enabled || string.IsNullOrEmpty(reasonName)) return false;
            if (reasonName == "Slope") return s.IgnoreSlope;
            if (reasonName == "Colliding") return s.IgnoreOverlap;
            if (reasonName == "Position") return s.IgnoreWater;
            return false;
        }
    }

    public static class BuildPatches
    {
        private const string HarmonyId = "ifz.modpack.build";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static bool _applied;
        private static BuildSection _s;
        private static int _overrides;

        private static FieldInfo _subjectField;
        private static Type _structureType;
        private static MethodInfo _getOverlapped;
        private static MethodInfo _getBoundingBox;   // MapObjectValidator.GetBoundingBox()
        private static MethodInfo _isInWater;        // MapObjectValidator.IsInWater(BoundingBox), 0.26.10+
        private static PropertyInfo _invalidReasonProp;
        private static int _roadLayer = -1;
        private static int _blockadeLayer = -1;

        public static bool Applied { get { return _applied; } }
        public static int Overrides { get { return _overrides; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            BuildSection section = cfg.Build;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("build freedom disabled by config");
                return 0;
            }

            _s = section;
            _roadLayer = LayerMask.NameToLayer("Road");
            _blockadeLayer = LayerMask.NameToLayer("Blockade");
            int applied = 0;

            // 1. slope / spacing / depleted resource (structures, walls, towers, gates, farmland).
            Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.ValidatableStructure");
            if (structure != null)
            {
                _structureType = structure;
                MethodInfo method = structure.GetMethod("IsInValidPosition",
                    BindingFlags.Public | BindingFlags.Instance);
                if (method != null)
                {
                    Harmony.Patch(method, null, new HarmonyMethod(typeof(BuildPatches)
                        .GetMethod("StructurePostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
            }

            // 2. overlap / water / road / inside-building.
            Type validator = ReflectionUtil.FindType("Gameplay.ObjectOnMap.MapObjectValidator");
            if (validator != null)
            {
                MethodInfo method = validator.GetMethod("IsInValidPosition",
                    BindingFlags.Public | BindingFlags.Instance);
                if (method != null)
                {
                    Harmony.Patch(method, null, new HarmonyMethod(typeof(BuildPatches)
                        .GetMethod("ValidatorPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
                _subjectField = validator.GetField("_subject",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _getOverlapped = validator.GetMethod("GetOverlappedCollider",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new Type[] { typeof(int).MakeByRefType() }, null);
                _getBoundingBox = validator.GetMethod("GetBoundingBox",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                _isInWater = _getBoundingBox == null ? null : validator.GetMethod("IsInWater",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { _getBoundingBox.ReturnType }, null);

                // 3. outer 2.5% ring: Bound is RawBound * 0.95, so building stops short of it.
                MethodInfo inBound = validator.GetMethod("IsInMapBound",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (inBound != null)
                {
                    Harmony.Patch(inBound, new HarmonyMethod(typeof(BuildPatches)
                        .GetMethod("MapBoundPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                    applied++;
                }
            }

            // 4. hand-drawn buildings: shape validity is cached on CustomBuildingData.
            Type custom = ReflectionUtil.FindType("Gameplay.Rebuilding.CustomBuildings.CustomBuildingData");
            if (custom != null)
            {
                MethodInfo method = custom.GetMethod("TestIsValid",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (method != null)
                {
                    Harmony.Patch(method, null, new HarmonyMethod(typeof(BuildPatches)
                        .GetMethod("CustomShapePostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
                _invalidReasonProp = custom.GetProperty("InValidReason",
                    BindingFlags.Public | BindingFlags.Instance);
            }

            // 5. wall runs: vanilla refuses the whole run when a segment clips a building.
            Type wall = ReflectionUtil.FindType("Gameplay.Rebuilding.Walls.WallConstructor");
            if (wall != null)
            {
                MethodInfo method = wall.GetMethod("IsValid",
                    BindingFlags.Public | BindingFlags.Instance);
                if (method != null)
                {
                    Harmony.Patch(method, null, new HarmonyMethod(typeof(BuildPatches)
                        .GetMethod("WallPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
            }

            _applied = applied > 0;
            ModPackLog.Info("build freedom armed | hooks=" + applied
                            + " slope=" + section.IgnoreSlope
                            + " spacing=" + section.IgnoreMinDistance
                            + " depleted=" + section.IgnoreResourceDepleted
                            + " bound=" + section.RaiseMapBound
                            + " road=" + section.IgnoreRoad
                            + " water=" + section.IgnoreWater
                            + " inside=" + section.IgnoreInsideBuilding
                            + " overlap=" + section.IgnoreOverlap
                            + " walls=" + section.IgnoreWallObstacles);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("build unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _overrides = 0;
            _subjectField = null;
            _structureType = null;
            _getOverlapped = null;
            _invalidReasonProp = null;
        }

        // ---- hooks ------------------------------------------------------------

        public static void StructurePostfix(ref bool __result, ref BuildBlockReason buildBlockReason)
        {
            if (__result || _s == null) return;
            if (!BuildFreedomMath.AllowForStructure(buildBlockReason, _s)) return;
            __result = true;
            buildBlockReason = BuildBlockReason.None;
            _overrides++;
        }

        public static void ValidatorPostfix(MapObjectValidator __instance, ref bool __result,
            ref BuildBlockReason buildBlockReason)
        {
            if (__result || _s == null || __instance == null) return;
            if (_structureType == null || _subjectField == null) return;
            object subject = _subjectField.GetValue(__instance);
            if (subject == null || !_structureType.IsInstanceOfType(subject)) return;

            bool roadOnly = buildBlockReason == BuildBlockReason.OverlappingOther
                            && _s.IgnoreRoad && !_s.IgnoreOverlap
                            && OnlyRoadOverlap(__instance);
            if (!BuildFreedomMath.AllowForValidator(buildBlockReason, true, roadOnly, _s)) return;
            if (buildBlockReason == BuildBlockReason.InWater
                && !BuildFreedomMath.AllowWater(InOpenWater(__instance), _s)) return;
            __result = true;
            buildBlockReason = BuildBlockReason.None;
            _overrides++;
        }

        public static bool MapBoundPrefix(BoundingBox boundingBox, ref bool __result)
        {
            if (_s == null || !_s.RaiseMapBound) return true;
            try
            {
                // Rect.Contains(Rect) is missing on this Unity version; compare edges directly.
                Rect outer = Map.RawBound;
                Rect inner = boundingBox.AsRect();
                __result = inner.xMin >= outer.xMin && inner.xMax <= outer.xMax
                           && inner.yMin >= outer.yMin && inner.yMax <= outer.yMax;
                return false;
            }
            catch (Exception)
            {
                return true; // fall back to the vanilla 95% bound
            }
        }

        public static void CustomShapePostfix(object __instance)
        {
            if (_s == null || __instance == null || _invalidReasonProp == null) return;
            object raw = _invalidReasonProp.GetValue(__instance, null);
            if (raw == null) return;
            if (!BuildFreedomMath.AllowCustomShape(raw.ToString(), _s)) return;
            try
            {
                object none = Enum.Parse(_invalidReasonProp.PropertyType, "None");
                _invalidReasonProp.SetValue(__instance, none, null);
                _overrides++;
            }
            catch (Exception)
            {
                // enum shape changed; leave vanilla verdict alone
            }
        }

        public static void WallPostfix(ref bool __result)
        {
            if (!BuildFreedomMath.AllowWall(__result, _s)) return;
            __result = true;
            _overrides++;
        }

        // ---- helpers ----------------------------------------------------------

        /// <summary>True when the footprint touches a real water body (0.26.10 physics check).</summary>
        private static bool InOpenWater(MapObjectValidator validator)
        {
            if (_isInWater == null || _getBoundingBox == null) return false;   // older game
            try
            {
                object box = _getBoundingBox.Invoke(validator, null);
                object hit = box == null ? null : _isInWater.Invoke(validator, new[] { box });
                return hit is bool && (bool)hit;
            }
            catch (Exception)
            {
                return true;   // unknown: keep the vanilla verdict rather than build in a lake
            }
        }

        private static bool OnlyRoadOverlap(MapObjectValidator validator)
        {
            if (_getOverlapped == null) return false;
            try
            {
                object[] args = new object[] { 0 };
                Collider[] colliders = _getOverlapped.Invoke(validator, args) as Collider[];
                int count = (int)args[0];
                if (colliders == null || count <= 0) return false;
                for (int i = 0; i < count; i++)
                {
                    Collider c = colliders[i];
                    if (c == null) continue;
                    int layer = c.gameObject.layer;
                    if (layer != _roadLayer && layer != _blockadeLayer) return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
