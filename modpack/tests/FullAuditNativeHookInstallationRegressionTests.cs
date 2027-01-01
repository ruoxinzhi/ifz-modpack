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
            CheckSicknessAuthority(resolved, check);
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

    private static void CheckSicknessAuthority(Dictionary<string, Type> resolved, Action<string, bool, string> check)
    {
        var observer = Harmony.PrefixInstalled;
        var active = NetPopulation.Active;
        var guest = NetPopulation.GuestMode;
        bool bound = NetPopulation.Bound;
        var gates = new Dictionary<string, Func<bool>>();
        try
        {
            resolved["Controllers.Sickness.SicknessController"] = typeof(Sickness);
            Harmony.PrefixInstalled = (method, prefix) =>
            {
                if (method.DeclaringType == typeof(Sickness))
                    gates.Add(method.Name, (Func<bool>)prefix.CreateDelegate(typeof(Func<bool>)));
            };
            NetPopulation.Install();
            bool connected = true, replica = true;
            NetPopulation.Active = () => connected;
            NetPopulation.GuestMode = () => replica;
            // An unguarded native method runs. Exercise the actual registered prefixes across role changes.
            bool Runs(string method) => !gates.TryGetValue(method, out var gate) || gate();
            bool MutatesWorld() => Runs("KillAndTurn") || Runs("MakeCitizensSick")
                || Runs("SetCriticalSick") || Runs("RemoveVaccineFromStockroom");
            bool NormalSimulation() => Runs("KillAndTurn") && Runs("MakeCitizensSick")
                && Runs("SetCriticalSick") && Runs("RemoveVaccineFromStockroom");
            check("Guest authority: sunset, meal and vaccine callbacks cannot roll casualties or erase stock",
                !MutatesWorld() && Runs("UpdateSickness") && Runs("HealCitizens"), "guest keeps native healing");
            connected = false;
            check("Guest authority: reconnecting is not permission to decide resident deaths", !MutatesWorld(), "recovering");
            replica = false;
            check("Guest authority: single player resumes local sickness decisions", NormalSimulation(), "offline");
            connected = true;
            check("Guest authority: the host still resolves all native sickness decisions", NormalSimulation(), "host");
        }
        finally
        {
            NetPopulation.Active = active; NetPopulation.GuestMode = guest;
            typeof(NetPopulation).GetProperty("Bound").SetValue(null, bound);
            Harmony.PrefixInstalled = observer;
        }
    }

    private sealed class Sickness
    {
        private void UpdateSickness() { }
        private void HealCitizens() { }
        private void KillAndTurn() { }
        private void MakeCitizensSick() { }
        private void SetCriticalSick() { }
        private void RemoveVaccineFromStockroom() { }
    }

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
