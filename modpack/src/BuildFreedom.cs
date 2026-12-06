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
        public static bool Applied { get { return BuildPlacementGates.Applied; } }
        public static int Overrides { get { return BuildPlacementGates.Overrides; } }
        public static int Apply(ModPackConfig cfg) { return BuildPlacementGates.Apply(cfg); }
        public static void RemoveAll() { BuildPlacementGates.RemoveAll(); }
    }
}
