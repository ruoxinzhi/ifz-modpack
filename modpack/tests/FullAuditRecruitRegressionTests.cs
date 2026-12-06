using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditRecruitRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    // The native boundary is unavailable outside Unity. These doubles retain the
    // field/property and five-argument shapes in the checked-in 0.26.11.21 corpus.
    private enum ResourceID { eq_basic_melee_weapon, eq_wear_default, eq_pistol, eq_vest }
    private sealed class StaticSkillInfo { public int SkillId { get; set; } }
    private class Building : Component { public Vector3 Position { get; set; } }
    private sealed class Structure : Building
    {
        public readonly SquadCreatorModule SquadCreatorModule = new SquadCreatorModule();
        public string Owner;
        public int Residents = 4, Weapons = 8, Gear = 8;
    }
    private sealed class Request
    {
        public ResourceID Weapon, Gear;
        public bool DuringTraining;
        public Structure Structure;
    }
    private sealed class SquadCreatorModule
    { public List<Request> Requests { get; } = new List<Request>(); }
    private sealed class SquadCreatorController
    {
        public readonly List<Structure> StructuresWithSquadCreator = new List<Structure>();
        public bool Refuse;
        public int Attempts;
        public void AddCreationRequestAtStructure(List<StaticSkillInfo> staticSkillInfos,
            ResourceID selectedWeapon, ResourceID selectedGear, Structure structure, bool duringTraining = false)
        {
            Attempts++;
            if (Refuse || structure.Residents <= 0) return;
            int take = Math.Min(structure.Residents, 4);
            structure.Residents -= take;
            if (selectedWeapon == ResourceID.eq_pistol) structure.Weapons -= take;
            if (selectedGear == ResourceID.eq_vest) structure.Gear -= take;
            structure.SquadCreatorModule.Requests.Add(new Request { Weapon = selectedWeapon,
                Gear = selectedGear, Structure = structure, DuringTraining = duringTraining });
        }
    }
    private sealed class SquadsCreator
    { public object CreateSquadFromRequest(Structure structure, Request request) { return new object(); } }

    public static void Run(Action<string, bool, string> check)
    {
        var state = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo f in typeof(NetRecruit).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            if (!f.IsLiteral && !f.IsInitOnly) state[f] = f.GetValue(null);
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        IDictionary resolved = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        var oldTypes = Snapshot(types); var oldResolved = Snapshot(resolved); var oldTimes = Snapshot(times);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden);
        object oldCount = assemblyCount.GetValue(null);
        try
        {
            // Warm dependencies before installing the explicit native type map.
            NetRecruit.Bind();
            types["Gameplay.Units.SquadCreatorController"] = typeof(SquadCreatorController);
            types["Gameplay.Rebuilding.Structure"] = typeof(Structure);
            types["Gameplay.Buildings.Building"] = typeof(Building);
            types["Gameplay.Units.SquadCreatorModule"] = typeof(SquadCreatorModule);
            types["Gameplay.Units.SquadsCreator"] = typeof(SquadsCreator);
            types["Gameplay.GameResources.ResourceID"] = typeof(ResourceID);
            types["Gameplay.Units.Skills.StaticSkillInfo"] = typeof(StaticSkillInfo);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            var native = new SquadCreatorController();
            resolved[typeof(SquadCreatorController)] = native;
            times[typeof(SquadCreatorController)] = Time.unscaledTime;
            NetRecruit.OwnerOf = s => ((Structure)s).Owner;
            NetRecruit.GuestMode = null;
            bool bound = NetRecruit.Bind();
            var mine = new Structure { Owner = "p1", Position = new Vector3(20f, 0f, 40f) };
            native.StructuresWithSquadCreator.Add(mine);
            string result = NetRecruit.RecruitAt(20f, 40f, "p1", 2, 3, null, 1);
            check("Recruit native field: an owned barracks accepts the host replay into the native training queue",
                bound && result == null && mine.SquadCreatorModule.Requests.Count == 1 && native.Attempts == 1,
                "bound=" + bound + " result=" + result + " queued=" + mine.SquadCreatorModule.Requests.Count);
            Request request = mine.SquadCreatorModule.Requests.Count == 1 ? mine.SquadCreatorModule.Requests[0] : null;
            check("Recruit native field: training keeps the selected equipment, flag and native resident payment",
                request != null && request.Structure == mine && request.Weapon == ResourceID.eq_pistol
                    && request.Gear == ResourceID.eq_vest && request.DuringTraining
                    && mine.Residents == 0 && mine.Weapons == 4 && mine.Gear == 4,
                "residents=" + mine.Residents + " weapons=" + mine.Weapons + " gear=" + mine.Gear);

            mine.Residents = 4; mine.Weapons = mine.Gear = 8; mine.SquadCreatorModule.Requests.Clear();
            result = NetRecruit.RecruitAt(20f, 40f, "p2", 2, 3, null, 1);
            check("Recruit ownership: another player's barracks cannot consume residents or equipment",
                result != null && mine.SquadCreatorModule.Requests.Count == 0
                    && mine.Residents == 4 && mine.Weapons == 8 && mine.Gear == 8 && native.Attempts == 1, result);
            mine.Residents = 0;
            result = NetRecruit.RecruitAt(20f, 40f, "p1", 2, 3, null, 1);
            check("Recruit rejection: no residents leaves the queue and equipment unchanged",
                result != null && mine.SquadCreatorModule.Requests.Count == 0
                    && mine.Residents == 0 && mine.Weapons == 8 && mine.Gear == 8 && native.Attempts == 2, result);
            native.Refuse = true; mine.Residents = 4;
            result = NetRecruit.RecruitAt(20f, 40f, "p1", 2, 3, null, 1);
            check("Recruit rejection: a native refusal is reported without fabricated success or payment",
                result != null && mine.SquadCreatorModule.Requests.Count == 0
                    && mine.Residents == 4 && mine.Weapons == 8 && mine.Gear == 8 && native.Attempts == 3, result);
            result = NetRecruit.RecruitAt(500f, 500f, "p1", 2, 3, null, 1);
            check("Recruit location: an out-of-range request cannot pick a distant barracks",
                result != null && mine.SquadCreatorModule.Requests.Count == 0
                    && mine.Residents == 4 && mine.Weapons == 8 && mine.Gear == 8 && native.Attempts == 3, result);
        }
        finally
        {
            foreach (var item in state) item.Key.SetValue(null, item.Value);
            Restore(types, oldTypes); Restore(resolved, oldResolved); Restore(times, oldTimes);
            assemblyCount.SetValue(null, oldCount);
        }
    }

    private static Dictionary<object, object> Snapshot(IDictionary dictionary)
    {
        var result = new Dictionary<object, object>();
        foreach (DictionaryEntry item in dictionary) result[item.Key] = item.Value;
        return result;
    }
    private static void Restore(IDictionary dictionary, Dictionary<object, object> saved)
    { dictionary.Clear(); foreach (var item in saved) dictionary[item.Key] = item.Value; }
}
