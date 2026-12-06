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
        }
        finally { BuildPatches.RemoveAll(); CustomBuildingData.StubReason = "None"; }
    }
    private sealed class OtherSubject : IValidationSubject { }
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
