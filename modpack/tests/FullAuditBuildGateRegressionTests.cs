using System;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.Rebuilding;
using Gameplay.ObjectOnMap;
using Gameplay.Rebuilding.CustomBuildings;

internal static class FullAuditBuildGateRegressionTests
{
    private static readonly BindingFlags Hooks = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static Type Gates { get { return typeof(BuildPatches).Assembly.GetType("IFZ.ModPack.BuildPlacementGates"); } }
    private static bool Adjust(string name, bool value)
    {
        MethodInfo method = Gates == null ? null : Gates.GetMethod(name, Hooks);
        return method == null ? value : (bool)method.Invoke(null, new object[] { value });
    }
    private static bool ScopedSlope(bool value, object subject)
    {
        MethodInfo method = Gates.GetMethod("AdjustStructureSlope", Hooks);
        return method == null ? Adjust("AdjustSlope", value)
            : (bool)method.Invoke(null, new object[] { value, subject });
    }
    private static bool Postfix(string name, bool value, params object[] leading)
    {
        MethodInfo method = Gates.GetMethod(name, Hooks);
        if (method == null) return value;
        object[] args = new object[leading.Length + 1];
        leading.CopyTo(args, 0); args[leading.Length] = value;
        method.Invoke(null, args); return (bool)args[leading.Length];
    }
    private static bool Validate(bool slope, bool water, bool inside, out BuildBlockReason reason)
    {
        bool result;
        if (!Adjust("AdjustSlope", slope)) { reason = BuildBlockReason.InvalidSlope; result = false; }
        else if (water) { reason = BuildBlockReason.InWater; result = false; }
        else if (inside) { reason = BuildBlockReason.InsideBuilding; result = false; }
        else { reason = BuildBlockReason.None; result = true; }
        if (Gates == null)
        {
            MethodInfo legacy = typeof(BuildPatches).GetMethod("StructurePostfix", Hooks);
            object[] args = { result, reason }; legacy.Invoke(null, args); result = (bool)args[0]; reason = (BuildBlockReason)args[1];
        }
        return result;
    }
    internal static void Run(Action<string, bool, string> check)
    {
        try
        {
            var cfg = new ModPackConfig { Enabled = true, Build = new BuildSection() };
            BuildPatches.Apply(cfg);
            bool wallPatched = false;
            foreach (string entry in HarmonyLib.Harmony.Active)
                if (entry.StartsWith("ifz.modpack.build|", StringComparison.Ordinal)
                    && entry.Contains("WallConstructor.IsValid")) wallPatched = true;
            check("Build gates: overloaded WallConstructor validation patches the executable core without ambiguity",
                wallPatched && BuildPlacementGates.Applied, "wallPatched=" + wallPatched);
            BuildBlockReason reason;
            bool valid = Validate(false, true, false, out reason);
            check("Build gates: ignoring a slope continues to the native water rejection",
                !valid && reason == BuildBlockReason.InWater, "valid=" + valid + " reason=" + reason);
            valid = Validate(false, false, true, out reason);
            check("Build gates: ignoring a slope continues to the native building-interior rejection",
                !valid && reason == BuildBlockReason.InsideBuilding, "valid=" + valid + " reason=" + reason);
            check("Build gates: an allowed slope with no later failure is accepted",
                Validate(false, false, false, out reason) && reason == BuildBlockReason.None, "only the requested gate changes");
            cfg.Build.IgnoreOverlap = true; BuildPatches.Apply(cfg);
            bool collision = Adjust("AdjustCustomCollision", true);
            CustomBuildingData.StubReason = collision ? "Colliding" : "Intersection";
            var custom = new CustomBuildingData(); custom.RunTestIsValid();
            if (Gates == null) typeof(BuildPatches).GetMethod("CustomShapePostfix", Hooks).Invoke(null, new object[] { custom });
            check("Build gates: ignoring custom collision still rejects a self-intersecting shape",
                custom.InValidReason == InvalidReason.Intersection, "reason=" + custom.InValidReason);
            cfg.Build.IgnoreWater = true; BuildPatches.Apply(cfg);
            check("Build gates: custom water allowance leaves the missing-ground check native",
                Gates != null && !Adjust("AdjustCustomWater", true), "water is relaxed independently of ground availability");
            bool totalResultPatched = false;
            foreach (string entry in HarmonyLib.Harmony.Active)
                if (entry.StartsWith("ifz.modpack.build|", StringComparison.Ordinal)
                    && (entry.Contains(".IsInValidPosition|False|True") || entry.Contains(".TestIsValid|False|True")
                        || entry.Contains(".IsValid|False|True"))) totalResultPatched = true;
            check("Build gates: no total-result postfix can skip later native validation",
                Gates != null && !totalResultPatched, "the installed boundaries must be individual gates");
            cfg.Build.IgnoreMinDistance = false; cfg.Build.IgnoreResourceDepleted = true;
            BuildPatches.Apply(cfg);
            var depleted = new Gameplay.Rebuilding.Farmlands.ClayPit { IsDeconstructing = true,
                DeconstructWork = new Gameplay.Rebuilding.Farmlands.ClayPit.FinishedWork { IsDone = true } };
            check("Build gates: allowing depleted pits leaves an ordinary spacing violation blocked",
                float.IsPositiveInfinity(BuildPlacementGates.AdjustSpacingDistance(1f, depleted))
                    && BuildPlacementGates.AdjustSpacingDistance(1f, new object()) == 1f,
                "each object in the native distance loop keeps its own rule");
            cfg.Build.IgnoreMinDistance = true; cfg.Build.IgnoreResourceDepleted = false;
            BuildPatches.Apply(cfg);
            check("Build gates: allowing ordinary spacing leaves a depleted resource violation blocked",
                BuildPlacementGates.AdjustSpacingDistance(1f, depleted) == 1f
                    && float.IsPositiveInfinity(BuildPlacementGates.AdjustSpacingDistance(1f, new object())),
                "the final reported reason cannot erase another object's restriction");
            MapEssentials.Map.RawBound = new UnityEngine.Rect(0f, 0f, 100f, 100f);
            var box = new Utilities.ValueTypes.BoundingBox { RectValue = new UnityEngine.Rect(0f, 0f, 10f, 10f) };
            bool bound = false;
            check("Build gates: player map expansion never changes an NPC or tree validator",
                BuildPlacementGates.MapBoundPrefix(new MapObjectValidator(new OtherSubject()), box, ref bound) && !bound,
                "only a validatable player placement can replace the map-bound gate");
            var validator = new MapObjectValidator(new ValidatableStructure());
            cfg.Build.IgnoreWater = true; cfg.Build.IgnoreDeepWater = false; BuildPatches.Apply(cfg);
            object[] waterArgs = { validator, true };
            Gates.GetMethod("DeepWaterPostfix", Hooks).Invoke(null, waterArgs);
            check("Build gates: shallow-water permission keeps the separate deep-water restriction",
                (bool)waterArgs[1], "the native deep-water gate still refuses open water");
            cfg.Build.IgnoreDeepWater = true; BuildPatches.Apply(cfg);
            waterArgs = new object[] { validator, true };
            Gates.GetMethod("DeepWaterPostfix", Hooks).Invoke(null, waterArgs);
            check("Build gates: explicit deep-water permission relaxes only its native gate",
                !(bool)waterArgs[1], "later interior and geometry gates remain independent");
            var npcFarm = new ValidatableStructure();
            MethodInfo npcHook = Gates.GetMethod("NpcFarmPostfix", Hooks);
            if (npcHook != null) npcHook.Invoke(null, new object[] { npcFarm });
            // The native NPC coroutine validates the object one frame after its factory returns.
            cfg.Build.IgnoreSlope = cfg.Build.IgnoreWater = cfg.Build.IgnoreDeepWater = true;
            cfg.Build.RaiseMapBound = true; BuildPatches.Apply(cfg);
            check("Build gates: an NPC farm retains native slope validation across a yielded frame and reapply",
                !ScopedSlope(false, npcFarm) && ScopedSlope(false, new ValidatableStructure()),
                "eligibility follows the object, not the coroutine thread or current frame");
            bound = false;
            check("Build gates: an actual NPC farmland keeps the native map boundary",
                BuildPlacementGates.MapBoundPrefix(new MapObjectValidator(npcFarm), box, ref bound) && !bound,
                "NPC farmlands are ValidatableStructure too");
            waterArgs = new object[] { new MapObjectValidator(npcFarm), true };
            Gates.GetMethod("DeepWaterPostfix", Hooks).Invoke(null, waterArgs);
            check("Build gates: an NPC farm keeps deep-water rejection after its factory scope ends",
                (bool)waterArgs[1], "the retained object marker protects shared validator gates");
            cfg.Build.IgnoreRoad = true; BuildPatches.Apply(cfg);
            MethodInfo areaRoad = Gates.GetMethod("AdjustAreaRoadDistance", Hooks);
            float playerDistance = areaRoad == null ? 0f : (float)areaRoad.Invoke(null, new object[] { 0f, new ValidatableStructure() });
            float npcDistance = areaRoad == null ? 0f : (float)areaRoad.Invoke(null, new object[] { 0f, npcFarm });
            check("Build gates: area structures honor IgnoreRoad in their separate nearest-road gate",
                float.IsPositiveInfinity(playerDistance) && npcDistance == 0f,
                "the road distance only changes for player placement");
            var road = new UnityEngine.Collider { gameObject = new UnityEngine.GameObject("road") { layer = 29 } };
            var building = new UnityEngine.Collider { gameObject = new UnityEngine.GameObject("building") { layer = 6 } };
            cfg.Build.IgnoreOverlap = false; BuildPatches.Apply(cfg);
            check("Build gates: fisherman ignores an opted-in road but retains a real building collision",
                !Postfix("FisherCollisionPostfix", true, road) && Postfix("FisherCollisionPostfix", true, building),
                "each native collider decision is changed separately");
            cfg.Build.IgnoreOverlap = true; BuildPatches.Apply(cfg);
            check("Build gates: fisherman overlap permission changes collision only",
                !Postfix("FisherCollisionPostfix", true, building), "later map and water checks still execute");
            MethodInfo fishBound = Gates.GetMethod("FisherMapBoundPrefix", Hooks);
            object[] fishArgs = { new Utilities.ValueTypes.BoundingBox { RectValue = new UnityEngine.Rect(101f, 0f, 1f, 1f) }, false };
            bool original = fishBound == null || (bool)fishBound.Invoke(null, fishArgs);
            check("Build gates: ignoring fisherman collision cannot accept a hut or water area outside the raw map",
                !original && !(bool)fishArgs[1], "BuildingIntersect combines collision and bounds in vanilla");
            cfg.Build.IgnoreWater = false; BuildPatches.Apply(cfg);
            check("Build gates: fisherman water restrictions remain enabled by default",
                Postfix("FisherWaterPostfix", true) && !Postfix("FisherWaterAreaPostfix", false),
                "separate native hut-water and fishing-area requirements");
            cfg.Build.IgnoreWater = true; BuildPatches.Apply(cfg);
            check("Build gates: explicit fisherman water permission changes both native water gates",
                !Postfix("FisherWaterPostfix", true) && Postfix("FisherWaterAreaPostfix", false),
                "height, map bounds and other collisions remain native");
        }
        finally { BuildPatches.RemoveAll(); CustomBuildingData.StubReason = "None"; }
    }
    private sealed class OtherSubject : IValidationSubject { }
}

// These signatures mirror the separately overridden native paths; Harmony records the hooks
// here, while NativeBuildGateProbe checks their actual game IL and factory return type.
public sealed class NpcZoneController
{
    private Gameplay.Rebuilding.ValidatableStructure MeasurePlaceForFarm() { return null; }
}

namespace Gameplay.Rebuilding.Farmlands
{
    public sealed class AreaStructure : Gameplay.Rebuilding.ValidatableStructure
    {
        public override bool IsInValidPosition(out Gameplay.Rebuilding.BuildBlockReason reason,
            System.Collections.Generic.List<UnityEngine.Collider> exclude = null)
        { reason = Gameplay.Rebuilding.BuildBlockReason.OnRoad; return false; }
    }
}
namespace Gameplay.ObjectOnMap
{
    public sealed class FishermanValidator
    {
        private bool IsBlockingConstruction(UnityEngine.Collider c) { return true; }
        private bool IsInMapBound(Utilities.ValueTypes.BoundingBox box) { return true; }
        public bool IsOnWater(object nodes) { return true; }
        public bool IsWaterAreaOnWater(object nodes) { return false; }
    }
}

namespace Gameplay.Rebuilding.Farmlands
{
    public sealed class ClayPit : Gameplay.Rebuilding.Structure
    {
        public bool IsDeconstructing;
        public FinishedWork DeconstructWork;
        public sealed class FinishedWork { public bool IsDone; }
    }
}
