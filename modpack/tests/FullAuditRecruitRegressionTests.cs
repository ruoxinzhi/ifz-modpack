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
        public readonly Draft Draft = new Draft();
        public string Owner;
        public bool IsHq;
        public bool IsClaimedByPlayer = true, IsDeconstructing, IsNpcStructure, IsDemolished, IsRuined;
        public string GetId() { return "recruit-hq"; }
        public int Residents = 4, Weapons = 8, Gear = 8;
    }
    private sealed class Draft { public bool HasSquadCreationModule = true; }
    private sealed class Section
    {
        public readonly SectionObject gameObject = new SectionObject();
        public Structure _structure;
        public void Disable() { gameObject.activeSelf = false; }
        public void Enable(Structure target, bool enabled) { if (enabled) gameObject.activeSelf = true; }
        public void ClosePanel() { gameObject.activeSelf = false; }
    }
    private sealed class SectionObject { public bool activeSelf = true; }
    private sealed class Bar { public Request SquadCreationRequest; }
    private sealed class BuildingPanel
    {
        public Structure _displayedStructure;
        public readonly Section createSquadPanel = new Section();
        public readonly Section squadRequestsQueuePanel = new Section();
        public readonly Section skillTrainingModule = new Section();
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
        public bool Refuse, Intercept;
        public int Attempts;
        public void AddCreationRequestAtStructure(List<StaticSkillInfo> staticSkillInfos,
            ResourceID selectedWeapon, ResourceID selectedGear, Structure structure, bool duringTraining = false)
        {
            if (Intercept && !NetRecruit.AddRequestPrefix(new object[] {
                staticSkillInfos, selectedWeapon, selectedGear, structure, duringTraining })) return;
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
            SaveAdmission(check, native, mine);
            RecruitmentAuthority(check, native, mine);
        }
        finally
        {
            foreach (var item in state) item.Key.SetValue(null, item.Value);
            Restore(types, oldTypes); Restore(resolved, oldResolved); Restore(times, oldTimes);
            assemblyCount.SetValue(null, oldCount);
        }
    }

    private static void RecruitmentAuthority(Action<string, bool, string> check,
        SquadCreatorController native, Structure headquarters)
    {
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Hidden);
        object wasHosting = hosting.GetValue(null);
        string previousSeat = NetCoop.CurrentOwner;
        var oldBases = NetBases.Export();
        var liveBases = new List<NetBases.Base>(NetBases.All);
        var panel = new BuildingPanel { _displayedStructure = headquarters };
        panel.squadRequestsQueuePanel._structure = headquarters;
        Action update = () => NetRecruit.RefreshPanel(panel, headquarters);
        var bar = new Bar();
        Func<bool> mayChangeQueue = () => NetRecruit.QueueActionPrefix(panel.squadRequestsQueuePanel, bar);
        Func<bool> mayOpenTraining = () => NetRecruit.PanelActionPrefix(panel);
        try
        {
            NetBases.Reset();
            headquarters.IsHq = true;
            NetBases.Base home = NetBases.Register(headquarters.GetId(), "p1", 20f, 40f, headquarters);
            NetRecruit.OwnerOf = NetCoop.OwnerOfStructure;
            NetRecruit.MySeat = () => "p0";
            NetRecruit.GuestMode = () => false;
            NetRecruit.Notify = _ => { };
            hosting.SetValue(null, true);
            native.Intercept = true;
            headquarters.Residents = 4; headquarters.Weapons = headquarters.Gear = 8;
            headquarters.SquadCreatorModule.Requests.Clear();
            int before = native.Attempts;
            var skills = new List<StaticSkillInfo>();
            Action click = () => native.AddCreationRequestAtStructure(skills, ResourceID.eq_pistol,
                ResourceID.eq_vest, headquarters, true);
            update();
            check("Recruit authority: foreign HQ hides creation, queue and open training choices",
                !panel.createSquadPanel.gameObject.activeSelf && !panel.squadRequestsQueuePanel.gameObject.activeSelf
                && !panel.skillTrainingModule.gameObject.activeSelf && !mayOpenTraining(),
                "controls=" + panel.createSquadPanel.gameObject.activeSelf + " training=" + mayOpenTraining());
            click();
            check("Recruit authority: a host cannot spend another player's HQ residents or equipment",
                native.Attempts == before && headquarters.Residents == 4 && headquarters.Weapons == 8
                && headquarters.Gear == 8 && headquarters.SquadCreatorModule.Requests.Count == 0,
                "attempts=" + (native.Attempts - before) + " residents=" + headquarters.Residents);

            headquarters.Residents = 4; headquarters.Weapons = headquarters.Gear = 8;
            headquarters.SquadCreatorModule.Requests.Clear();
            before = native.Attempts;
            string result = NetRecruit.RecruitAt(20f, 40f, "", 2, 3, null, 1);
            check("Recruit authority: empty seats cannot queue training",
                result != null && native.Attempts == before && headquarters.Residents == 4,
                result ?? "accepted a missing seat");

            headquarters.Residents = 4; headquarters.Weapons = headquarters.Gear = 8;
            headquarters.SquadCreatorModule.Requests.Clear();
            before = native.Attempts;
            NetCoop.Enter("p1");
            var env = new NetCmd.Env { RecruitEx = NetRecruit.RecruitAt };
            NetMessage request = NetCmd.EncSquadRecruit(20f, 40f, "p0", 2, 3, null, 1, 17);
            var answer = new NetReader(NetCmd.Execute(request, env).Payload);
            answer.U16();
            click();
            check("Recruit authority: authenticated guest replay runs once without lending its seat to host clicks",
                answer.Bool() && native.Attempts == before + 1 && headquarters.Residents == 0
                && headquarters.Weapons == 4 && headquarters.Gear == 4 && headquarters.SquadCreatorModule.Requests.Count == 1,
                "attempts=" + (native.Attempts - before));
            NetCoop.Enter("p2");
            before = native.Attempts;
            request = NetCmd.EncSquadRecruit(20f, 40f, "p1", 2, 3, null, 1, 18);
            answer = new NetReader(NetCmd.Execute(request, env).Payload);
            answer.U16();
            check("Recruit authority: a forged owner field cannot override the sender's actual seat",
                !answer.Bool() && native.Attempts == before, "attempts=" + (native.Attempts - before));

            home.Owner = "p0";
            update();
            headquarters.Residents = 4;
            click();
            check("Recruit authority: acquiring the HQ restores its native creation and queue controls",
                panel.createSquadPanel.gameObject.activeSelf && panel.squadRequestsQueuePanel.gameObject.activeSelf
                && native.Attempts == before + 1 && headquarters.Residents == 0 && mayOpenTraining(),
                "attempts=" + (native.Attempts - before));
            bar.SquadCreationRequest = new Request();
            bool staleBar = mayChangeQueue();
            bar.SquadCreationRequest = headquarters.SquadCreatorModule.Requests[0];
            check("Recruit authority: the owner can act on a live queue entry but not a recycled one",
                !staleBar && mayChangeQueue(), "stale=" + staleBar + " current=" + mayChangeQueue());
            foreach (string condition in new[] { "unclaimed", "deconstructing", "npc", "ruined", "demolished" })
            {
                headquarters.IsClaimedByPlayer = condition != "unclaimed";
                headquarters.IsDeconstructing = condition == "deconstructing";
                headquarters.IsNpcStructure = condition == "npc";
                headquarters.IsRuined = condition == "ruined";
                headquarters.IsDemolished = condition == "demolished";
                headquarters.Residents = 4;
                int prior = native.Attempts;
                update();
                click();
                check("Recruit authority: stale seat ownership cannot reopen training after state change: " + condition,
                    !panel.createSquadPanel.gameObject.activeSelf && !mayOpenTraining() && !mayChangeQueue()
                    && native.Attempts == prior && headquarters.Residents == 4, "attempts=" + (native.Attempts - prior));
            }
            headquarters.IsDemolished = false;
            update();
            home.Owner = "p1";
            headquarters.Residents = 4;
            before = native.Attempts;
            click();
            check("Recruit authority: ownership changes invalidate an already open confirm callback immediately",
                native.Attempts == before && headquarters.Residents == 4, "attempts=" + (native.Attempts - before));
            check("Recruit authority: a stale queue callback cannot cancel or reorder another HQ's training",
                !mayChangeQueue() && !mayOpenTraining(), "allowed=" + mayChangeQueue());
            hosting.SetValue(null, false);
            int guestOrders = 0;
            NetRecruit.GuestMode = () => true;
            NetRecruit.CanSend = () => true;
            NetRecruit.SendRecruitEx = (x, z, owner, weapon, gear, ids, training) => guestOrders++;
            click();
            check("Recruit authority: a guest cannot issue training orders to a foreign HQ",
                native.Attempts == before && guestOrders == 0, "guest orders=" + guestOrders);
            NetRecruit.MySeat = () => "p1";
            click();
            check("Recruit authority: a guest forwards its own training without mutating the local queue",
                native.Attempts == before && guestOrders == 1 && headquarters.Residents == 4,
                "guest orders=" + guestOrders);
            NetBases.Fallen(home.Key, 1);
            click();
            check("Recruit authority: retired HQ ownership cannot authorize new orders",
                native.Attempts == before && guestOrders == 1, "guest orders=" + guestOrders);
            hosting.SetValue(null, true);
            NetRecruit.GuestMode = () => false;
            NetBases.Reset();
            click();
            check("Recruit authority: unassigned buildings cannot supply local multiplayer recruitment",
                native.Attempts == before, "attempts=" + (native.Attempts - before));
            hosting.SetValue(null, false);
            before = native.Attempts;
            click();
            check("Recruit authority: single player retains native recruitment without network ownership",
                native.Attempts == before + 1 && mayChangeQueue() && mayOpenTraining(),
                "attempts=" + (native.Attempts - before));
        }
        finally
        {
            native.Intercept = false;
            hosting.SetValue(null, wasHosting);
            NetCoop.Enter(previousSeat);
            NetBases.Import(oldBases);
            foreach (NetBases.Base old in liveBases) NetBases.Find(old.Key).Structure = old.Structure;
        }
    }

    private static void SaveAdmission(Action<string, bool, string> check,
        SquadCreatorController native, Structure mine)
    {
        FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", Hidden);
        object previousConfig = saveConfig.GetValue(null);
        string notice = null;
        native.Refuse = false;
        NetRecruit.GuestMode = () => false;
        NetRecruit.Notify = text => notice = text;
        var skills = new List<StaticSkillInfo>();
        object[] args = { skills, ResourceID.eq_pistol, ResourceID.eq_vest, mine, true };
        try
        {
            saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
            GameplayPersistence.NativeSavePrefix();
            int attempts = native.Attempts;
            bool runNative = NetRecruit.AddRequestPrefix(args);
            if (runNative) native.AddCreationRequestAtStructure(skills, ResourceID.eq_pistol, ResourceID.eq_vest, mine, true);
            check("Recruit save: the native host button preserves residents equipment and queue while saving",
                GameplayPersistence.NativeSaveInProgress && !runNative && native.Attempts == attempts
                    && mine.Residents == 4 && mine.Weapons == 8 && mine.Gear == 8
                    && mine.SquadCreatorModule.Requests.Count == 0 && !string.IsNullOrEmpty(notice),
                "native=" + runNative + " attempts=" + native.Attempts + " residents=" + mine.Residents);

            mine.Residents = 4; mine.Weapons = mine.Gear = 8; mine.SquadCreatorModule.Requests.Clear();
            attempts = native.Attempts;
            IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            IDictionary resolved = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
            IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
            types["Gameplay.Units.SquadCreatorController"] = typeof(SquadCreatorController);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            resolved[typeof(SquadCreatorController)] = native;
            times[typeof(SquadCreatorController)] = Time.unscaledTime;
            string result = NetRecruit.RecruitAt(20f, 40f, "p1", 2, 3, null, 1);
            check("Recruit save: a direct host execution refuses before native residents or equipment are consumed",
                result != null && native.Attempts == attempts && mine.Residents == 4
                    && mine.Weapons == 8 && mine.Gear == 8 && mine.SquadCreatorModule.Requests.Count == 0,
                result ?? "the native training request ran during saving");

            GameplayPersistence.NativeSavedPostfix(false, null);
            mine.Residents = 4; mine.Weapons = mine.Gear = 8; mine.SquadCreatorModule.Requests.Clear();
            attempts = native.Attempts;
            runNative = NetRecruit.AddRequestPrefix(args);
            if (runNative) native.AddCreationRequestAtStructure(skills, ResourceID.eq_pistol, ResourceID.eq_vest, mine, true);
            check("Recruit save: completing the save restores normal native host recruitment",
                !GameplayPersistence.NativeSaveInProgress && runNative && native.Attempts == attempts + 1
                    && mine.Residents == 0 && mine.Weapons == 4 && mine.Gear == 4
                    && mine.SquadCreatorModule.Requests.Count == 1,
                "native=" + runNative + " attempts=" + native.Attempts + " residents=" + mine.Residents);

            mine.Residents = 4; mine.Weapons = mine.Gear = 8; mine.SquadCreatorModule.Requests.Clear();
            attempts = native.Attempts;
            result = NetRecruit.RecruitAt(20f, 40f, "p1", 2, 3, null, 1);
            check("Recruit save: completing the save restores direct host execution with the same request",
                result == null && native.Attempts == attempts + 1 && mine.Residents == 0
                    && mine.Weapons == 4 && mine.Gear == 4 && mine.SquadCreatorModule.Requests.Count == 1,
                result ?? "native training queued after saving completed");
        }
        finally
        {
            GameplayPersistence.NativeSavedPostfix(false, null);
            saveConfig.SetValue(null, previousConfig);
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
