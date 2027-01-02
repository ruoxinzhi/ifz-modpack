using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using IFZ.ModPack;

internal static class FunctionalCoopAuthorityRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private sealed class ClaimBuilding
    {
        public bool IsClaimedByPlayer;
        public int Made;
        public string GetId() { return "claim-target"; }
        public void MarkAsClaimedByPlayer() { IsClaimedByPlayer = true; Made++; }
        public void MakePartOfZone() { IsClaimedByPlayer = true; Made++; }
    }

    private sealed class RepairBuilding
    {
        public bool IsClaimedByPlayer = true, IsRepairing, IsRepairable = true, IsRuined = true;
        public readonly Health Health = new Health();
        public readonly Machine StateMachine = new Machine();
        public int Repairs;
        public string GetId() { return "ruined-target"; }
        public void StartRepairing() { Repairs++; IsRepairing = true; }
    }

    private sealed class Health { public bool IsMax; }
    private sealed class State { public string StateType = "Ruined"; }
    private sealed class Machine
    {
        public readonly State CurrentState = new State();
        public bool IsRuined { get { return true; } }
        public bool IsCompleted { get { return false; } }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil)
            .GetField("Resolved", Static).GetValue(null);
        var savedTypes = new Dictionary<string, Type>(types);
        var savedActive = new HashSet<string>(Harmony.Active);
        Action<MethodBase, MethodInfo> observer = Harmony.PrefixInstalled;
        var active = NetStructureOrders.Active;
        var guest = NetStructureOrders.GuestMode;
        var canSend = NetStructureOrders.CanSend;
        var seat = NetStructureOrders.MySeat;
        var submit = NetStructureOrders.Submit;
        var snapshot = NetStructureOrders.Snapshot;
        var say = NetStructureOrders.Say;
        object oldMirror = typeof(NetStructureOrders).GetField("_mirror", Static).GetValue(null);
        var notices = new List<string>();
        var requests = new List<NetStructureOrders.Intent>();
        var prefixes = new Dictionary<MethodBase, MethodInfo>();
        string oldOwner = NetCoop.CurrentOwner;
        var savedBases = NetBases.Export();
        try
        {
            types["UI.InfoPanels.NewStructurePanelInfo"] = typeof(UI.InfoPanels.NewStructurePanelInfo);
            types["UI.InfoPanels.RuinedStructurePanelInfo"] = typeof(UI.InfoPanels.RuinedStructurePanelInfo);
            types["UI.InfoPanels.CustomizationProcessPanel"] = typeof(UI.InfoPanels.CustomizationProcessPanel);
            types["Controllers.CustomizeBuildingController"] = typeof(Controllers.CustomizeBuildingController);
            types["Gameplay.Units.Workers.WorkSystem.Works.CustomizationWork"] =
                typeof(Gameplay.Units.Workers.WorkSystem.Works.CustomizationWork);
            Harmony.PrefixInstalled = (target, prefix) => prefixes[target] = prefix;
            NetStructureOrders.Install();
            NetStructureOrders.Active = () => true;
            NetStructureOrders.GuestMode = () => true;
            NetStructureOrders.CanSend = () => true;
            NetStructureOrders.MySeat = () => "p2";
            NetStructureOrders.Submit = intent => requests.Add(intent);
            NetStructureOrders.Say = notices.Add;
            typeof(NetStructureOrders).GetField("_mirror", Static).SetValue(null, 0);

            var panelType = typeof(UI.InfoPanels.NewStructurePanelInfo);
            var claimTarget = panelType.GetMethod("OnClaimCallback",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var claimPrefix = Prefix(prefixes, claimTarget);
            check("Coop authority: the building claim button is hooked",
                claimPrefix != null, "missing OnClaimCallback prefix");
            check("Coop authority: area deconstruction is refused on a synchronized guest",
                NetInputGuard.BlockedWhenRouting("AreaDeconstructCursor", true, true),
                "area deconstruction has no host route and must not run locally");
            NetBases.Reset();
            NetBases.Register("retired-warehouse", "p2", 0f, 0f, new ClaimBuilding());
            NetBases.Release("retired-warehouse", "p2");
            bool stale = false;
            foreach (NetBases.Base record in NetBases.All)
                if (record != null && record.Key == "retired-warehouse") stale = true;
            check("Coop authority: retired headquarters leaves no ownerless roster record",
                !stale, "ownerless rows would keep roster diffs busy");
            if (claimPrefix != null)
            {
                var claim = new ClaimBuilding();
                var panel = new UI.InfoPanels.NewStructurePanelInfo { _displayedStructure = claim };
                bool local = (bool)claimPrefix.Invoke(null, new object[] { panel });
                check("Coop authority: a guest claim is submitted instead of mutating locally",
                    !local && requests.Count == 1 && requests[0].Kind == 5
                    && requests[0].Key == "claim-target" && claim.Made == 0,
                    "local=" + local + " requests=" + requests.Count);
            }
            var hostClaim = new ClaimBuilding();
            NetStructureOrders.Snapshot = () => new List<object> { hostClaim };
            NetStructureOrders.GuestMode = () => false;
            NetCoop.Enter("p2");
            string hostClaimError = NetStructureOrders.Execute(new NetStructureOrders.Intent
            { Kind = 5, Key = "claim-target" });
            check("Coop authority: the host claim binds the structure to the requesting seat",
                hostClaimError == null && hostClaim.Made == 1 && hostClaim.IsClaimedByPlayer
                && NetCoop.OwnerOfStructure(hostClaim) == "p2",
                "error=" + (hostClaimError ?? "none"));
            NetStructureOrders.Snapshot = snapshot;
            NetStructureOrders.GuestMode = () => true;

            var ruinType = typeof(UI.InfoPanels.RuinedStructurePanelInfo);
            var ruinedClaimTarget = ruinType.GetMethod("OnClaimClicked",
                BindingFlags.Instance | BindingFlags.NonPublic);
            check("Coop authority: the ruined-building claim button is hooked",
                Prefix(prefixes, ruinedClaimTarget) != null, "missing ruined OnClaimClicked prefix");
            var repairTarget = ruinType.GetMethod("OnRepairButtonClicked",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var repairPrefix = Prefix(prefixes, repairTarget);
            check("Coop authority: the ruined-building repair button is hooked",
                repairPrefix != null, "missing ruined repair prefix");
            if (repairPrefix != null)
            {
                var building = new RepairBuilding();
                NetCoop.BindStructure(building, "p2");
                requests.Clear(); notices.Clear();
                var panel = new UI.InfoPanels.RuinedStructurePanelInfo { Structure = building };
                bool local = (bool)repairPrefix.Invoke(null, new object[] { panel });
                check("Coop authority: ruined repair sends the host intent and does not mutate locally",
                    !local && requests.Count == 1 && requests[0].Kind == NetStructureOrders.Repair
                    && requests[0].Key == "ruined-target" && building.Repairs == 0,
                    "local=" + local + " requests=" + requests.Count + " repairs=" + building.Repairs);
            }

            var repairAllTarget = ruinType.GetMethod("OnRepairAllButtonClicked",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var repairAllPrefix = Prefix(prefixes, repairAllTarget);
            if (repairAllPrefix != null)
            {
                var building = new RepairBuilding();
                NetCoop.BindStructure(building, "p2");
                requests.Clear(); notices.Clear();
                var panel = new UI.InfoPanels.RuinedStructurePanelInfo { Structure = building };
                bool local = (bool)repairAllPrefix.Invoke(null, new object[] { panel });
                check("Coop authority: ruined mass repair sends one host intent with All set",
                    !local && requests.Count == 1 && requests[0].Kind == NetStructureOrders.Repair
                    && requests[0].All && requests[0].Key == "ruined-target" && building.Repairs == 0,
                    "local=" + local + " requests=" + requests.Count + " all="
                    + (requests.Count == 0 ? "none" : requests[0].All.ToString()));
            }

            foreach (var pair in new[]
            {
                new KeyValuePair<Type, string>(typeof(UI.InfoPanels.NewStructurePanelInfo), "OnCustomizeCallback"),
                new KeyValuePair<Type, string>(typeof(UI.InfoPanels.CustomizationProcessPanel), "OnCancelButtonClicked"),
                new KeyValuePair<Type, string>(typeof(Controllers.CustomizeBuildingController), "OnConstructionConfirmed"),
                new KeyValuePair<Type, string>(typeof(Gameplay.Units.Workers.WorkSystem.Works.CustomizationWork), "DeleteWork")
            })
            {
                var target = pair.Key.GetMethod(pair.Value, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var prefix = Prefix(prefixes, target);
                if (prefix == null) continue;
                notices.Clear();
                prefix.Invoke(null, prefix.GetParameters().Length == 0 ? null : new object[] { null });
                check("Coop authority: " + pair.Key.Name + "." + pair.Value + " is host-only",
                    notices.Count > 0 && notices[0].Contains("房主"),
                    "notices=" + notices.Count);
            }
        }
        finally
        {
            NetStructureOrders.Active = active;
            NetStructureOrders.GuestMode = guest;
            NetStructureOrders.CanSend = canSend;
            NetStructureOrders.MySeat = seat;
            NetStructureOrders.Submit = submit;
            NetStructureOrders.Snapshot = snapshot;
            NetStructureOrders.Say = say;
            typeof(NetStructureOrders).GetField("_mirror", Static).SetValue(null, oldMirror);
            NetCoop.Enter(oldOwner);
            Harmony.PrefixInstalled = observer;
            Harmony.Active.Clear();
            Harmony.Active.UnionWith(savedActive);
            types.Clear();
            foreach (var pair in savedTypes) types[pair.Key] = pair.Value;
            NetBases.Import(savedBases);
        }
    }

    private static MethodInfo Prefix(Dictionary<MethodBase, MethodInfo> prefixes, MethodInfo target)
    {
        MethodInfo prefix;
        return target != null && prefixes.TryGetValue(target, out prefix) ? prefix : null;
    }
}

namespace UI.InfoPanels
{
    public sealed class NewStructurePanelInfo
    {
        public object _displayedStructure;
        private void OnClaimCallback() { }
        private void OnCustomizeCallback() { }
    }
    public sealed class RuinedStructurePanelInfo
    {
        public object Structure;
        private void OnClaimClicked() { }
        private void OnRepairButtonClicked() { }
        private void OnRepairAllButtonClicked() { }
    }
    public sealed class CustomizationProcessPanel
    {
        private void OnCancelButtonClicked() { }
    }
}

namespace Controllers
{
    public sealed class CustomizeBuildingController
    {
        private void OnConstructionConfirmed() { }
    }
}

namespace Gameplay.Units.Workers.WorkSystem.Works
{
    public sealed class CustomizationWork
    {
        public void DeleteWork() { }
    }
}
