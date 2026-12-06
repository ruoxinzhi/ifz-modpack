using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using IFZ.ModPack;

internal static class FullAuditNativeHookInstallationRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const string Owner = "ifz.modpack.construction-orders|";

    internal static void Run(Action<string, bool, string> check)
    {
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        var oldResolved = new Dictionary<string, Type>(resolved);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Static);
        object oldCount = assemblyCount.GetValue(null);
        var oldPatches = new HashSet<string>(Harmony.Active);
        int oldPatchCalls = Harmony.PatchCalls, oldUnpatchCalls = Harmony.UnpatchCalls;
        try
        {
            resolved["Gameplay.Rebuilding.Structure"] = typeof(AbstractStructure);
            resolved["Gameplay.Rebuilding.PlaceableStructure"] = typeof(PlaceableStructure);
            resolved["Gameplay.Buildings.Building"] = typeof(Building);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            NetConstructionOrders.Install();
            check("Construction hook installation: the abstract resource-drop slot is never registered",
                !Registered(typeof(AbstractStructure), "DropResources"), "abstract method has no IL body");
            check("Construction hook installation: placeable resource dropping is gated at its concrete native body",
                Registered(typeof(PlaceableStructure), "DropResources"), "placeable override");
            check("Construction hook installation: city-building resource dropping is gated at its concrete native body",
                Registered(typeof(Building), "DropResources"), "building override");
            bool allBodies = true;
            foreach (string patch in Harmony.Active)
                if (patch.StartsWith(Owner, StringComparison.Ordinal))
                    foreach (Type type in new[] { typeof(AbstractStructure), typeof(PlaceableStructure), typeof(Building) })
                        foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                            if (patch.Contains("|" + type.FullName + "." + method.Name + "|"))
                                allBodies &= !method.IsAbstract && method.GetMethodBody() != null;
            check("Construction hook installation: registered native resource methods all have executable IL", allBodies, "abstract-slot regression");
        }
        finally
        {
            Harmony.Active.Clear(); foreach (string patch in oldPatches) Harmony.Active.Add(patch);
            Harmony.PatchCalls = oldPatchCalls; Harmony.UnpatchCalls = oldUnpatchCalls;
            resolved.Clear(); foreach (var pair in oldResolved) resolved.Add(pair.Key, pair.Value);
            assemblyCount.SetValue(null, oldCount);
        }
    }

    private static bool Registered(Type type, string name)
    { return Harmony.Active.Contains(Owner + type.FullName + "." + name + "|True|False"); }

    // The native Structure slot is abstract. Both overriding bodies must be hooked,
    // including Building's empty implementation, rather than the abstract slot.
    private abstract class AbstractStructure { public abstract void DropResources(); }
    private sealed class PlaceableStructure : AbstractStructure { public override void DropResources() { } }
    private sealed class Building : AbstractStructure
    {
        public override void DropResources() { }
        private void InitializeScavengeWorkAndGenerateResources() { }
    }
}
