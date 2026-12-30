using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FunctionalStructureAuditRegressionTests
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Recipe { public string Id; }
    private sealed class Recipes
    {
        public readonly List<Recipe> productions = new List<Recipe>();
        public Recipe GetProductionData(string id) { return productions.Find(item => item.Id == id); }
    }
    private sealed class Work
    {
        public readonly Structure Structure;
        public readonly Recipes Data = new Recipes();
        private Recipe _productionData, _nextProductionData;
        public int Changes, Cancels, SetterCalls, UiEvents;
        public float CurrentProductionTime { get; private set; }
        public float Progress { get; private set; }
        public float ProductionLimit { get; private set; } = 99f;
        public Recipe ProductionData
        {
            get { return _productionData; }
            set { SetterCalls++; _productionData = value; OnProductionDataChange?.Invoke(value); }
        }
        public Recipe NextProductionData { get { return _nextProductionData; } }
        public event Action<Recipe> OnProductionDataChange;
        public event Action<Recipe> OnNextProductionDataChange;
        public event Action<float> OnProgressUpdated;
        public Work(Structure structure)
        {
            Structure = structure;
            Data.productions.Add(new Recipe { Id = "food" });
            Data.productions.Add(new Recipe { Id = "ammo" });
            Data.productions.Add(new Recipe { Id = "locked" });
            _productionData = Data.productions[0];
            OnProductionDataChange += recipe => UiEvents++;
            OnNextProductionDataChange += recipe => UiEvents++;
        }
        public void ChangeProduction(Recipe recipe)
        {
            Changes++;
            if (ReferenceEquals(_productionData, recipe)) { _nextProductionData = null; return; }
            if (CurrentProductionTime == 0f) ProductionData = recipe;
            else { _nextProductionData = recipe; OnNextProductionDataChange?.Invoke(recipe); }
        }
        public void CancelNextProduction() { Cancels++; _nextProductionData = null; }
        public void BeginCycle(float time) { CurrentProductionTime = time; Progress = time / 10f; }
        public void SetProgress(float value, bool silent = false) { Progress = value; if (!silent) OnProgressUpdated?.Invoke(value); }
        public void SetProductionLimit(float value) { ProductionLimit = value; }
    }
    private sealed class Health
    {
        public float Hp = 50f;
        public float MaxHp { get { return 100f; } }
        public bool IsMax { get { return Hp >= MaxHp; } }
        public event Action OnHealthUpdated;
        public void SetHp(float hp) { Hp = hp; OnHealthUpdated?.Invoke(); }
        public bool IsDead() { return Hp <= 0f; }
    }
    private enum StateKind { Completed, Repairing, Ruined, Constructing, Depleted }
    private sealed class Machine
    {
        private readonly Structure _structure;
        public bool IsCompleted { get { return !IsRepairing && !IsRuined && !IsConstructing; } }
        public bool IsRepairing;
        public bool IsRuined;
        public bool IsConstructing;
        public Machine(Structure structure) { _structure = structure; }
        public void ChangeTo(StateKind kind, bool silently = false)
        {
            IsRepairing = kind == StateKind.Repairing; IsRuined = kind == StateKind.Ruined;
            IsConstructing = kind == StateKind.Constructing;
            if (kind == StateKind.Completed && _structure.ProductionWork == null) _structure.ProductionWork = new Work(_structure);
            if (IsRepairing && _structure.RepairWork == null) _structure.RepairWork = new Repair(_structure);
            if (!IsRepairing) _structure.RepairWork = null;
        }
    }
    private sealed class Repair
    {
        public readonly Structure Structure;
        public bool CanCancel { get; private set; } = true;
        public float Progress { get; private set; }
        public Repair(Structure structure) { Structure = structure; }
        public void DeleteWork() { Structure.Cancellations++; Structure.StateMachine.ChangeTo(StateKind.Completed); }
        public void SetProgress(float value, bool silent = false) { Progress = value; }
        public void SetCancelStatus(bool canCancel) { CanCancel = canCancel; }
    }
    private sealed class ProductionSettings { public bool isProductionLimited = true; }
    private sealed class Draft
    {
        public string Id = "workshop";
        public bool HasProductionModule = true, HasStorageModule = true, HasWorkersModule = true, IsPrivateStockroom;
        public readonly ProductionSettings ProductionsData = new ProductionSettings();
    }
    private class Structure : Gameplay.Buildings.Building
    {
        public string Id;
        public string GetId() { return Id; }
        public readonly Draft Draft = new Draft();
        public readonly Health Health = new Health();
        public Work ProductionWork;
        public readonly Machine StateMachine;
        public Repair RepairWork;
        public int Repairs, Cancellations, Refreshes;
        public readonly PanelController InfoPanelController = new PanelController();
        public bool IsClaimedByPlayer = true, IsRepairable = true, IsNpcStructure;
        public bool IsDone { get { return StateMachine.IsCompleted; } }
        public bool IsRuined { get { return StateMachine.IsRuined; } }
        public bool IsRepairing { get { return StateMachine.IsRepairing; } }
        public bool IsDeconstructing, IsDemolished;
        public bool IsDemolishedOrRubble { get; set; }
        public Structure(string id) { Id = id; StateMachine = new Machine(this); ProductionWork = new Work(this); }
        public void StartRepairing() { Repairs++; StateMachine.ChangeTo(StateKind.Repairing); }
        public void RefreshInfoPanelIfShowing()
        { Refreshes++; if (InfoPanelController.CurrentDisplayedPanel != null) InfoPanelController.CurrentDisplayedPanel.IsOpen = false; }
    }
    private sealed class ProductionPanel
    {
        public Work _productionWork; public int WaitingRefreshes; public bool Waiting;
        public bool Exhausted;
        public void RefreshWaitingState() { WaitingRefreshes++; Waiting = _productionWork.NextProductionData != null; }
        public void ShowModuleWithStructure(Structure structure)
        { _productionWork = structure.ProductionWork; Exhausted = _productionWork.ProductionLimit == 0f; }
    }
    private sealed class Module
    {
        public bool Visible = true;
        public int Subscriptions = 1;
        public void Enable(Structure structure, bool enabled) { if (enabled) { Visible = true; Subscriptions++; } }
        public void Disable() { if (Visible) { Subscriptions--; Visible = false; } }
    }
    private sealed class PanelController { public DisplayPanel CurrentDisplayedPanel; }
    private sealed class DisplayPanel
    {
        public Structure Structure; public ProductionPanel productionPanel; public bool IsOpen = true;
        public readonly Module storagePanel = new Module(), workersPanel = new Module();
    }
    private sealed class Bar { public Recipe ProductionData; }
    private sealed class CityStructure
    {
        private readonly string _id;
        public CityStructure(int id) { _id = "unclaimed-" + id; }
        public string GetId() { return _id; }
    }
    private sealed class GatesContainer { public readonly List<object> Gates = new List<object>(); }
    private sealed class OtherProducer
    {
        private readonly Structure _structure;
        public OtherProducer(string id) { _structure = new Structure(id); }
        public string GetId() { return _structure.Id; }
        public Draft Draft { get { return _structure.Draft; } }
        public Work ProductionWork { get { return _structure.ProductionWork; } }
        public Machine StateMachine { get { return _structure.StateMachine; } }
        public bool IsClaimedByPlayer { get { return true; } }
        public bool IsDone { get { return true; } }
    }
    private sealed class RepairPanel
    {
        public Structure Structure;
        public void OnRepairCallback() { }
        public void OnRepairAllCallback() { }
    }
    // Native lifecycle boundaries from ConstructingState.ClearBuildWork, CompleteState.Exit
    // and the Gate/Farmland/Tower OnConstructionDone overrides. State changes alone do
    // not enable gates, bind crop progress or initialize a tower's storage capacity.
    private class LifecycleStructure : Structure
    {
        public new readonly LifecycleMachine StateMachine;
        public new LifecycleRepair RepairWork;
        public Construction BuildStructureWork;
        public Construction BuildWork { get { return BuildStructureWork; } }
        public readonly Dictionary<Gameplay.GameResources.ResourceID, float> RepairCost =
            new Dictionary<Gameplay.GameResources.ResourceID, float>();
        public readonly Dictionary<Gameplay.GameResources.ResourceID, int> ResourceCrates =
            new Dictionary<Gameplay.GameResources.ResourceID, int>();
        public Crates ResourcesContainer { get { return new Crates(ResourceCrates); } }
        public new readonly LifecyclePanelController InfoPanelController = new LifecyclePanelController();
        public int CompletionCallbacks, RefundedResources, OpenTransitions, Capacity;
        public float CropProgress = -1f, DisplayedRepairWood = -1f;
        protected bool GateEnabled;
        public new bool IsDone { get { return StateMachine.IsCompleted; } }
        public new bool IsRepairing { get { return StateMachine.IsRepairing; } }
        public new bool IsRuined { get { return StateMachine.IsRuined; } }
        public LifecycleStructure(string id, bool production = true) : base(id)
        {
            Draft.HasProductionModule = production; if (!production) ProductionWork = null;
            StateMachine = new LifecycleMachine(this);
            Health.OnHealthUpdated += () =>
            { float wood; RepairCost.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out wood); DisplayedRepairWood = wood; };
        }
        public IDictionary GetRepairCost() { return RepairCost; }
        public new void StartRepairing() { Repairs++; StateMachine.ChangeTo(StateKind.Repairing); }
        public sealed class Crates
        {
            private readonly Dictionary<Gameplay.GameResources.ResourceID, int> _counts;
            public Crates(Dictionary<Gameplay.GameResources.ResourceID, int> counts) { _counts = counts; }
            public int GetCratesCount(Gameplay.GameResources.ResourceID resource) { int count; return _counts.TryGetValue(resource, out count) ? count : 0; }
        }
        public bool TryOpenDoor() { if (!GateEnabled) return false; OpenTransitions++; return true; }
        public void StartConstruction()
        {
            ProductionWork = null; StateMachine.ChangeTo(StateKind.Constructing);
            BuildStructureWork = new Construction(this); BuildStructureWork.OnDone += OnConstructionDone;
        }
        protected virtual void OnConstructionDone(Construction work)
        {
            StateMachine.ChangeTo(StateKind.Completed); CompletionCallbacks++;
        }
        public sealed class NativeState { public StateKind StateType; }
        public sealed class LifecycleMachine
        {
            private readonly LifecycleStructure _structure;
            public NativeState CurrentState = new NativeState { StateType = StateKind.Completed };
            public bool IsCompleted { get { return CurrentState.StateType == StateKind.Completed; } }
            public bool IsRepairing { get { return CurrentState.StateType == StateKind.Repairing; } }
            public bool IsRuined { get { return CurrentState.StateType == StateKind.Ruined; } }
            public bool IsConstructing { get { return CurrentState.StateType == StateKind.Constructing; } }
            public LifecycleMachine(LifecycleStructure structure) { _structure = structure; }
            public void ChangeTo(StateKind state, bool silently = false)
            {
                if (IsConstructing && _structure.BuildStructureWork != null)
                {
                    _structure.BuildStructureWork.OnDone -= _structure.OnConstructionDone;
                    _structure.BuildStructureWork.DeleteWork();
                }
                CurrentState = new NativeState { StateType = state };
                if (state == StateKind.Completed && _structure.Draft.HasProductionModule)
                    _structure.ProductionWork = new Work(_structure);
                if (IsRepairing) _structure.RepairWork = new LifecycleRepair(_structure);
                else _structure.RepairWork = null;
            }
        }
        public sealed class Construction
        {
            private readonly LifecycleStructure _structure;
            private bool _isDone;
            public readonly Dictionary<Gameplay.GameResources.ResourceID, int> UsedResources =
                new Dictionary<Gameplay.GameResources.ResourceID, int> { { Gameplay.GameResources.ResourceID.res_wood, 7 } };
            public float Progress;
            public event Action<Construction> OnDone;
            public readonly List<MirrorWorker> _workers = new List<MirrorWorker>();
            public readonly HashSet<MirrorWorker> _workersWorking = new HashSet<MirrorWorker>();
            public Construction(LifecycleStructure structure) { _structure = structure; }
            public void SetProgress(float progress, bool silent = false) { Progress = progress; }
            public void DeleteWork()
            { if (!_isDone) foreach (int amount in UsedResources.Values) _structure.RefundedResources += amount; UsedResources.Clear();
                foreach (MirrorWorker person in _workers) person.UnassignCalls++; _workers.Clear(); _workersWorking.Clear(); }
            public void BuildImmediately() { _isDone = true; OnDone?.Invoke(this); }
        }
        public sealed class LifecycleRepair
        {
            public readonly LifecycleStructure Structure;
            public readonly Dictionary<Gameplay.GameResources.ResourceID, float> InitialCost;
            public readonly Dictionary<Gameplay.GameResources.ResourceID, int> Cost = new Dictionary<Gameplay.GameResources.ResourceID, int>();
            public readonly Dictionary<Gameplay.GameResources.ResourceID, int> TotalCost = new Dictionary<Gameplay.GameResources.ResourceID, int>();
            public readonly Dictionary<Gameplay.GameResources.ResourceID, int> UsedResources = new Dictionary<Gameplay.GameResources.ResourceID, int>();
            public IReadOnlyDictionary<Gameplay.GameResources.ResourceID, int> ConstructionCost { get { return Cost; } }
            public Action<LifecycleStructure, Gameplay.GameResources.ResourceID, float, float> ResourceUsed;
            public bool CanCancel = true; public float Progress;
            public readonly List<MirrorWorker> _workers = new List<MirrorWorker>();
            public readonly HashSet<MirrorWorker> _workersWorking = new HashSet<MirrorWorker>();
            public LifecycleRepair(LifecycleStructure structure)
            {
                Structure = structure; InitialCost = new Dictionary<Gameplay.GameResources.ResourceID, float>(structure.RepairCost);
                foreach (var cost in structure.RepairCost) Cost[cost.Key] = TotalCost[cost.Key] = (int)Math.Round(cost.Value);
            }
            public void DeleteWork()
            {
                foreach (int amount in UsedResources.Values) Structure.RefundedResources += amount; UsedResources.Clear();
                foreach (MirrorWorker person in _workers) person.UnassignCalls++; _workers.Clear(); _workersWorking.Clear();
                Structure.Cancellations++; Structure.StateMachine.ChangeTo(StateKind.Completed);
            }
            public void SetProgress(float progress, bool silent = false) { Progress = progress; }
            public void SetCancelStatus(bool value) { CanCancel = value; }
            public void ForceResourcesUpdate()
            {
                foreach (var cost in Cost)
                {
                    int used, crates; UsedResources.TryGetValue(cost.Key, out used); Structure.ResourceCrates.TryGetValue(cost.Key, out crates);
                    ResourceUsed?.Invoke(Structure, cost.Key, used + crates, TotalCost[cost.Key]);
                }
            }
        }
        public sealed class MirrorWorker { public int UnassignCalls; }
        public sealed class LifecyclePanelController { public LifecycleRepairPanel CurrentDisplayedPanel; }
        public sealed class LifecycleRepairPanel
        {
            public readonly LifecycleStructure Structure;
            public readonly LifecycleRepair _displayedWork;
            public readonly Dictionary<Gameplay.GameResources.ResourceID, float> DisplayedUsed = new Dictionary<Gameplay.GameResources.ResourceID, float>();
            public readonly Dictionary<Gameplay.GameResources.ResourceID, float> DisplayedTotal = new Dictionary<Gameplay.GameResources.ResourceID, float>();
            public LifecycleRepairPanel(LifecycleStructure structure)
            {
                Structure = structure; _displayedWork = structure.RepairWork;
                foreach (var cost in _displayedWork.ConstructionCost) { DisplayedUsed[cost.Key] = 0f; DisplayedTotal[cost.Key] = cost.Value; }
                _displayedWork.ResourceUsed += (updating, resource, used, total) =>
                {
                    // Model the native UpdateCostProgress Harmony boundary after ResourceUsed is raised.
                    object[] args = { updating, resource, used, total };
                    typeof(NetStructureOrders).GetMethod("RepairCostProgressPrefix", Static)?.Invoke(null, args);
                    if (ReferenceEquals(updating.RepairWork, _displayedWork))
                    { DisplayedUsed[resource] = (float)args[2]; DisplayedTotal[resource] = (float)args[3]; }
                };
                _displayedWork.ForceResourcesUpdate();
            }
            public void UpdateProgressPercent(float progress) { }
        }
    }
    private sealed class GateLifecycleStructure : LifecycleStructure
    {
        public GateLifecycleStructure(string id) : base(id, false) { }
        protected override void OnConstructionDone(Construction work)
        { base.OnConstructionDone(work); GateEnabled = true; }
    }
    private sealed class FarmLifecycleStructure : LifecycleStructure
    {
        public FarmLifecycleStructure(string id) : base(id) { }
        protected override void OnConstructionDone(Construction work)
        { base.OnConstructionDone(work); ProductionWork.OnProgressUpdated += progress => CropProgress = progress; }
    }
    private sealed class TowerLifecycleStructure : LifecycleStructure
    {
        public TowerLifecycleStructure(string id) : base(id, false) { }
        protected override void OnConstructionDone(Construction work)
        { Capacity = 40; base.OnConstructionDone(work); }
    }
    private static readonly List<object> Requests = new List<object>();
    private static readonly List<NetMessage> Broadcasts = new List<NetMessage>();
    public static void Capture(object request) { Requests.Add(request); }

    private sealed class BuildingActions
    {
        private void OnDeconstructCallback() { }
        private void OnDeadaptCallback() { }
        private void OnPlantExplosivesCallback() { }
        private void OnDetonateCallback() { }
    }
    private sealed class DemolishPanel { private void OnDeleted() { } private void OnResumed() { } }
    private sealed class DeadaptPanel { private void OnDeleted() { } private void OnResumed() { } }
    private sealed class ExplosivesPanel { private void OnCancelButtonClicked() { } }

    private static void CheckBuildingActions(Action<string, bool, string> check)
    {
        var panels = new Dictionary<string, Type>
        {
            { "UI.InfoPanels.NewStructurePanelInfo", typeof(BuildingActions) },
            { "UI.InfoPanels.WorksPanels.DemolishWorkPanel", typeof(DemolishPanel) },
            { "UI.InfoPanels.WorksPanels.DeadaptWorkPanel", typeof(DeadaptPanel) },
            { "UI.InfoPanels.StructurePlantingExplosivesPanelInfo", typeof(ExplosivesPanel) }
        };
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        var savedTypes = new Dictionary<string, Type>(types);
        var active = new HashSet<string>(HarmonyLib.Harmony.Active);
        var observer = HarmonyLib.Harmony.PrefixInstalled;
        var prefixes = new Dictionary<MethodBase, MethodInfo>();
        var notices = new List<string>();
        var say = NetStructureOrders.Say;
        var room = NetStructureOrders.Active;
        var guestMode = NetStructureOrders.GuestMode;
        var mirrorDepth = typeof(NetStructureOrders).GetField("_mirror", Static).GetValue(null);
        try
        {
            foreach (var panel in panels) types[panel.Key] = panel.Value;
            HarmonyLib.Harmony.PrefixInstalled = (target, prefix) =>
            { if (panels.ContainsValue(target.DeclaringType)) prefixes.Add(target, prefix); };
            NetStructureOrders.Install();
            NetStructureOrders.Say = notices.Add;
            void Verify(string stage, bool activeRoom, bool guest, bool mirror, bool allow)
            {
                NetStructureOrders.Active = () => activeRoom;
                NetStructureOrders.GuestMode = () => guest;
                Set(typeof(NetStructureOrders), "_mirror", mirror ? 1 : 0);
                notices.Clear();
                int admitted = 0;
                foreach (var prefix in prefixes.Values)
                    if ((bool)prefix.Invoke(null, null)) admitted++;
                check("Functional structure: destructive native building actions " + stage,
                    prefixes.Count == 9 && admitted == (allow ? 9 : 0) && Requests.Count == 0
                    && notices.Count == (allow ? 0 : 9) && notices.TrueForAll(text => text.Contains("房主")),
                    "hooks=" + prefixes.Count + " allowed=" + admitted + " notices=" + notices.Count);
            }
            Verify("are refused on a synchronized guest", true, true, false, false);
            Verify("stay refused while recovering", false, true, false, false);
            Verify("preserve replica application", true, true, true, true);
            Verify("remain native for the host", true, false, false, true);
            Verify("remain native in solo play", false, false, false, true);
        }
        finally
        {
            NetStructureOrders.Say = say;
            NetStructureOrders.Active = room; NetStructureOrders.GuestMode = guestMode;
            Set(typeof(NetStructureOrders), "_mirror", mirrorDepth);
            HarmonyLib.Harmony.PrefixInstalled = observer;
            HarmonyLib.Harmony.Active.Clear(); HarmonyLib.Harmony.Active.UnionWith(active);
            types.Clear(); foreach (var pair in savedTypes) types[pair.Key] = pair.Value;
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        Type module = typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetStructureOrders");
        var saved = new Dictionary<FieldInfo, object>();
        if (module != null)
            foreach (FieldInfo field in module.GetFields(Static))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        string owner = NetCoop.CurrentOwner;
        float time = UnityEngine.Time.unscaledTime;
        object previousSession = typeof(NetPatches).GetField("_session", Static).GetValue(null);
        object previousHosting = typeof(NetPatches).GetField("_hosting", Static).GetValue(null);
        try
        {
            NetCoop.ResetSaveState();
            var own = new Structure("structure-own"); var other = new Structure("structure-other");
            var same = new Structure("structure-own-second"); var alternate = new UpgradedBuilding("structure-other-type");
            alternate.Draft.Id = "farm";
            List<object> structures = new List<object> { own, other, same, alternate };
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { own.Id, "p1" }, { other.Id, "p2" },
                { same.Id, "p1" }, { alternate.Id, "p1" } });
            Set(module, "Snapshot", (Func<List<object>>)(() => structures));
            Set(module, "Broadcast", (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            Set(module, "Active", (Func<bool>)(() => true));
            Set(module, "GuestMode", (Func<bool>)(() => true));
            Set(module, "CanSend", (Func<bool>)(() => true));
            Set(module, "MySeat", (Func<string>)(() => "p1"));
            Set(module, "Unlocked", (Func<string, bool>)(id => id != "locked"));
            FieldInfo send = module == null ? null : module.GetField("Submit", Static);
            if (send != null) send.SetValue(null, Delegate.CreateDelegate(send.FieldType,
                typeof(FunctionalStructureAuditRegressionTests).GetMethod("Capture")));
            Requests.Clear();
            CheckBuildingActions(check);
            object routed = Call(module, "ProductionPrefix", new ProductionPanel { _productionWork = own.ProductionWork },
                new Bar { ProductionData = own.ProductionWork.Data.GetProductionData("ammo") }, true);
            check("Functional structure: guest native recipe selection routes once without mutating its local workshop",
                routed is bool && !(bool)routed && Requests.Count == 1 && own.ProductionWork.Changes == 0
                    && Convert.ToBoolean(GameBridge.Member(Requests[0], "All")),
                "requests=" + Requests.Count + " local changes=" + own.ProductionWork.Changes);
            Set(module, "CanSend", (Func<bool>)(() => false)); Requests.Clear();
            Call(module, "ProductionPrefix", new ProductionPanel { _productionWork = own.ProductionWork },
                new Bar { ProductionData = own.ProductionWork.Data.GetProductionData("ammo") }, false);
            check("Functional structure: unsynchronized guests cannot queue or apply native production edits",
                Requests.Count == 0 && own.ProductionWork.Changes == 0, "requests=" + Requests.Count);
            Set(module, "CanSend", (Func<bool>)(() => true));
            Requests.Clear();
            object lockedUi = Call(module, "ProductionPrefix", new ProductionPanel { _productionWork = own.ProductionWork },
                new Bar { ProductionData = own.ProductionWork.Data.GetProductionData("locked") }, false);
            check("Functional structure: clicking a locked recipe preserves native research information without sending a paid edit",
                Equals(lockedUi, true) && Requests.Count == 0 && own.ProductionWork.Changes == 0,
                "native research UI=" + lockedUi + " requests=" + Requests.Count);
            Set(module, "GuestMode", (Func<bool>)(() => false));
            NetCoop.Enter("p1");
            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", Static);
            object previousSaveConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                string refusal = NetStructureOrders.Execute(new NetStructureOrders.Intent
                { Kind = NetStructureOrders.Production, Key = own.Id, Recipe = "ammo" });
                check("Functional structure: direct production changes are refused during an in-flight save",
                    GameplayPersistence.NativeSaveInProgress && refusal != null && own.ProductionWork.Changes == 0
                        && own.ProductionWork.ProductionData.Id == "food",
                    "refusal=" + refusal + " changes=" + own.ProductionWork.Changes);
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, previousSaveConfig);
                own.ProductionWork = new Work(own);
            }
            own.IsDemolishedOrRubble = true;
            string rubbleRefusal = NetStructureOrders.Execute(new NetStructureOrders.Intent
            { Kind = NetStructureOrders.Production, Key = own.Id, Recipe = "ammo" });
            check("Current game production: a living rubble building cannot change its production",
                rubbleRefusal != null && own.ProductionWork.Changes == 0 && own.ProductionWork.ProductionData.Id == "food",
                "refusal=" + rubbleRefusal + " changes=" + own.ProductionWork.Changes);
            own.IsDemolishedOrRubble = false;
            own.ProductionWork = new Work(own);
            NetCoop.Enter("p2");
            Call(module, "ProductionPrefix", new ProductionPanel { _productionWork = own.ProductionWork },
                new Bar { ProductionData = own.ProductionWork.Data.GetProductionData("ammo") }, false);
            check("Functional structure: host native UI runs as its seat and restores an enclosing owner's context",
                NetCoop.CurrentOwner == "p2" && own.ProductionWork.ProductionData.Id == "ammo",
                "restored owner=" + NetCoop.CurrentOwner);
            NetCoop.Enter("p1");
            Broadcasts.Clear();
            bool accepted = Accepted(NetCmd.Execute(Command(1, own.Id, "ammo", true), new NetCmd.Env()));
            check("Functional structure: native bulk production includes compatible owned building drafts and subclasses",
                accepted && own.ProductionWork.ProductionData.Id == "ammo" && same.ProductionWork.ProductionData.Id == "ammo"
                    && other.ProductionWork.ProductionData.Id == "food" && alternate.ProductionWork.ProductionData.Id == "ammo",
                "accepted=" + accepted + " own=" + own.ProductionWork.ProductionData.Id + " foreign=" + other.ProductionWork.ProductionData.Id);
            check("Functional structure: an accepted edit publishes changed state before its command returns",
                Broadcasts.Count == 1 && Broadcasts[0].Type == 23, "immediate packets=" + Broadcasts.Count);
            int immediate = Broadcasts.Count;
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            int firstTick = Broadcasts.Count;
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            check("Functional structure: unchanged authority settings do not rebroadcast on every scan",
                firstTick >= immediate && Broadcasts.Count == firstTick, "first tick packets=" + firstTick + " repeated=" + Broadcasts.Count);
            int changes = own.ProductionWork.Changes;
            bool locked = Accepted(NetCmd.Execute(Command(1, own.Id, "locked", false), new NetCmd.Env()));
            bool unknown = Accepted(NetCmd.Execute(Command(1, own.Id, "nonexistent", false), new NetCmd.Env()));
            bool foreign = Accepted(NetCmd.Execute(Command(1, other.Id, "ammo", false), new NetCmd.Env()));
            check("Functional structure: locked invalid and foreign recipe requests are rejected before any native mutation",
                !locked && !unknown && !foreign && own.ProductionWork.Changes == changes && other.ProductionWork.Changes == 0,
                "locked=" + locked + " unknown=" + unknown + " foreign=" + foreign);
            own.ProductionWork.BeginCycle(4f); own.ProductionWork.ChangeProduction(own.ProductionWork.Data.GetProductionData("food"));
            alternate.ProductionWork.BeginCycle(4f); alternate.ProductionWork.ChangeProduction(alternate.ProductionWork.Data.GetProductionData("food"));
            bool cancelled = Accepted(NetCmd.Execute(Command(2, own.Id, "food", true), new NetCmd.Env()));
            check("Functional structure: cancelling queued production reaches the host's real work",
                cancelled && own.ProductionWork.NextProductionData == null && own.ProductionWork.Cancels == 1
                    && alternate.ProductionWork.NextProductionData == null && alternate.ProductionWork.Cancels == 1,
                "accepted=" + cancelled + " cancellations=" + own.ProductionWork.Cancels);
            bool repaired = Accepted(NetCmd.Execute(Command(3, own.Id, "", true), new NetCmd.Env()));
            check("Functional structure: native repair-all affects only valid same-type owned structures",
                repaired && own.Repairs == 1 && same.Repairs == 1 && other.Repairs == 0 && alternate.Repairs == 0,
                "accepted=" + repaired + " own=" + own.Repairs + " foreign=" + other.Repairs);
            if (own.RepairWork != null) own.RepairWork.SetCancelStatus(false);
            bool forbiddenCancel = Accepted(NetCmd.Execute(Command(4, own.Id, "", false), new NetCmd.Env()));
            check("Functional structure: noncancellable native repair refuses cancellation and keeps its work",
                !forbiddenCancel && own.IsRepairing && own.Cancellations == 0, "accepted=" + forbiddenCancel);
            if (own.RepairWork != null) own.RepairWork.SetCancelStatus(true);
            bool repairCancelled = Accepted(NetCmd.Execute(Command(4, own.Id, "", false), new NetCmd.Env()));
            check("Functional structure: a permitted repair cancellation deletes exactly the owner's real work",
                repairCancelled && !own.IsRepairing && own.Cancellations == 1 && same.IsRepairing,
                "accepted=" + repairCancelled + " cancellations=" + own.Cancellations);

            own.StartRepairing(); own.RepairWork.SetProgress(0.4f, true);
            own.ProductionWork.SetProductionLimit(37f);
            own.ProductionWork.BeginCycle(4f); own.ProductionWork.ChangeProduction(own.ProductionWork.Data.GetProductionData("food"));
            structures = new List<object> { own };
            object packets = Call(module, "Baseline");
            var replica = new Structure(own.Id); replica.Health.Hp = 100f;
            Call(module, "Reset");
            structures = new List<object>(); Set(module, "GuestMode", (Func<bool>)(() => true)); Requests.Clear();
            if (packets is IEnumerable)
                foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            structures.Add(replica); UnityEngine.Time.unscaledTime += 1f; Call(module, "ApplyPending");
            check("Functional structure: late-join state waits for its building and restores authoritative production and repair",
                packets is IEnumerable && replica.ProductionWork.ProductionData.Id == "ammo"
                    && replica.ProductionWork.NextProductionData?.Id == "food"
                    && replica.ProductionWork.CurrentProductionTime == 4f && replica.ProductionWork.Progress == 0.4f && replica.IsRepairing
                    && replica.RepairWork != null && replica.RepairWork.Progress == 0.4f && replica.Health.Hp == 50f,
                "current=" + replica.ProductionWork.ProductionData.Id + " repairing=" + replica.IsRepairing);
            Call(module, "ApplyPending");
            check("Functional structure: mirrored settings do not issue commands invoke paid edits or duplicate repair start",
                Requests.Count == 0 && replica.ProductionWork.Changes == 0 && replica.ProductionWork.SetterCalls == 0
                    && replica.ProductionWork.Cancels == 0 && replica.Repairs <= 1 && replica.ProductionWork.UiEvents > 0,
                "requests=" + Requests.Count + " paid edits=" + replica.ProductionWork.Changes);
            check("Functional structure: late-join finite production limits replace the guest's independently generated limit",
                replica.ProductionWork.ProductionLimit == 37f, "remaining production=" + replica.ProductionWork.ProductionLimit);
            check("Functional structure: a synchronized guest cannot run production or repair simulation",
                Equals(Call(module, "SimulationPrefix"), false) && Equals(Call(module, "MutationPrefix"), false),
                "guest native paid work remains host-only");
            Set(module, "GuestMode", (Func<bool>)(() => false));
            structures = new List<object> { own }; own.RepairWork.DeleteWork(); own.Health.Hp = 100f;
            own.ProductionWork.ChangeProduction(own.ProductionWork.Data.GetProductionData("ammo"));
            packets = Call(module, "Baseline");
            Set(module, "GuestMode", (Func<bool>)(() => true)); structures = new List<object> { replica };
            if (packets is IEnumerable) foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending"); Call(module, "ApplyPending");
            check("Functional structure: host repair cancellation restores completed state once and clears queued production",
                !replica.IsRepairing && replica.Cancellations == 1 && replica.ProductionWork.NextProductionData == null
                    && replica.Health.Hp == 100f && replica.ProductionWork.Changes == 0,
                "repair cancellations=" + replica.Cancellations + " hp=" + replica.Health.Hp);
            var shown = new DisplayPanel { Structure = replica, productionPanel = new ProductionPanel { _productionWork = replica.ProductionWork } };
            replica.InfoPanelController.CurrentDisplayedPanel = shown;
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { own };
            own.ProductionWork.ChangeProduction(own.ProductionWork.Data.GetProductionData("food"));
            packets = Call(module, "Baseline");
            shown.IsOpen = true; shown.productionPanel.Waiting = false;
            Set(module, "GuestMode", (Func<bool>)(() => true)); structures = new List<object> { replica };
            if (packets is IEnumerable) foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: mirrored recipe changes refresh native waiting bars without toggling the open panel closed",
                shown.IsOpen && shown.productionPanel.Waiting && shown.productionPanel.WaitingRefreshes > 0 && replica.Refreshes == 0,
                "open=" + shown.IsOpen + " waiting=" + shown.productionPanel.Waiting + " refreshes=" + replica.Refreshes);
            for (int n = 0; n < 3; n++) Call(module, "RefreshPanels", replica, true);
            shown.storagePanel.Disable(); shown.workersPanel.Disable();
            check("Functional structure: rebinding an already-open native module leaves no resource subscriptions after close",
                shown.storagePanel.Subscriptions == 0 && shown.workersPanel.Subscriptions == 0 && shown.IsOpen,
                "storage subscriptions=" + shown.storagePanel.Subscriptions + " worker subscriptions=" + shown.workersPanel.Subscriptions);
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { own };
            own.ProductionWork.SetProductionLimit(0f); packets = Call(module, "Baseline");
            Set(module, "GuestMode", (Func<bool>)(() => true)); structures = new List<object> { replica };
            if (packets is IEnumerable) foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: exhausted host production refreshes the visible native module without closing its panel",
                replica.ProductionWork.ProductionLimit == 0f && shown.productionPanel.Exhausted && shown.IsOpen
                    && !shown.storagePanel.Visible && !shown.workersPanel.Visible,
                "remaining=" + replica.ProductionWork.ProductionLimit + " exhausted=" + shown.productionPanel.Exhausted);
            structures.Clear();
            if (packets is IEnumerable) foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "Reset");
            var later = new Structure(own.Id); later.Health.Hp = 25f; structures.Add(later); Call(module, "ApplyPending");
            check("Functional structure: leaving a world discards pending state before an identical id appears later",
                later.Health.Hp == 25f, "later world hp=" + later.Health.Hp);
            using (var current = new NetSession(NetRole.Client, "structure") { Diagnostic = true })
            using (var obsolete = new NetSession(NetRole.Client, "structure") { Diagnostic = true })
            {
                Set(typeof(NetPatches), "_hosting", false); Set(typeof(NetPatches), "_session", current);
                typeof(NetPatches).GetMethod("Wire", Static).Invoke(null, new object[] { obsolete });
                foreach (NetMessage packet in (IEnumerable)packets) obsolete.OnStructureState?.Invoke(packet);
                Call(module, "ApplyPending");
                check("Functional structure: obsolete session callbacks cannot overwrite a reconnect's buildings",
                    later.Health.Hp == 25f, "reconnected hp=" + later.Health.Hp);
            }
            int scans = 0; structures.Clear(); Call(module, "Reset");
            Set(module, "Snapshot", (Func<List<object>>)(() => { scans++; return structures; }));
            if (packets is IEnumerable) foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            for (int n = 0; n < 20; n++) Call(module, "ApplyPending");
            check("Functional structure: unresolved late-join objects do not rescan the scene every frame",
                scans == 1, "scene scans across twenty frames=" + scans);
            Call(module, "Reset"); Set(module, "GuestMode", (Func<bool>)(() => false));
            structures = new List<object> { own }; own.StartRepairing(); packets = Call(module, "Baseline");
            var unfinishedReplica = new LifecycleStructure(own.Id); unfinishedReplica.StartConstruction();
            structures = new List<object> { unfinishedReplica };
            Set(module, "GuestMode", (Func<bool>)(() => true));
            if (packets is IEnumerable) foreach (object packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: a late-join constructing replica materializes native production before mirroring existing repair",
                unfinishedReplica.ProductionWork != null && unfinishedReplica.ProductionWork.ProductionData.Id == "ammo"
                    && unfinishedReplica.ProductionWork.NextProductionData?.Id == "food"
                    && unfinishedReplica.ProductionWork.CurrentProductionTime == 4f && unfinishedReplica.IsRepairing,
                "production exists=" + (unfinishedReplica.ProductionWork != null) + " repairing=" + unfinishedReplica.IsRepairing);
            LifecycleStructure nativeHost = new GateLifecycleStructure("native-completion");
            nativeHost.StartRepairing();
            nativeHost.RepairCost[Gameplay.GameResources.ResourceID.res_wood] = 7.5f;
            nativeHost.RepairCost[Gameplay.GameResources.ResourceID.res_ammo] = 2f;
            nativeHost.RepairWork.Cost[Gameplay.GameResources.ResourceID.res_wood] = 5;
            nativeHost.RepairWork.TotalCost[Gameplay.GameResources.ResourceID.res_wood] = 8;
            nativeHost.RepairWork.UsedResources[Gameplay.GameResources.ResourceID.res_wood] = 3;
            nativeHost.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] = 2;
            nativeHost.RepairWork.SetProgress(0.5f, true);
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { nativeHost.Id, "p1" } });
            Call(module, "Reset"); Set(module, "GuestMode", (Func<bool>)(() => false));
            structures = new List<object> { nativeHost }; packets = Call(module, "Baseline");
            LifecycleStructure nativeReplica = new GateLifecycleStructure(nativeHost.Id); nativeReplica.StartConstruction();
            nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] = 0;
            structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending"); Call(module, "ApplyPending");
            check("Functional structure: late-join repairing gate runs native completion before repairing and opens afterwards",
                nativeReplica.IsRepairing && nativeReplica.TryOpenDoor() && nativeReplica.CompletionCallbacks == 1
                    && nativeReplica.RefundedResources == 0,
                "callbacks=" + nativeReplica.CompletionCallbacks + " gate opens=" + nativeReplica.OpenTransitions
                    + " capacity=" + nativeReplica.Capacity + " refund=" + nativeReplica.RefundedResources);
            float initialWood;
            bool repairCostRestored = nativeReplica.RepairWork != null
                && nativeReplica.RepairWork.InitialCost.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out initialWood)
                && initialWood == 7.5f && nativeReplica.DisplayedRepairWood == 7.5f;
            check("Functional structure: native repair initialization and health tooltip see the host's exact repair ledger",
                repairCostRestored, "displayed wood=" + nativeReplica.DisplayedRepairWood);
            var repairPanel = new LifecycleStructure.LifecycleRepairPanel(nativeReplica);
            nativeReplica.InfoPanelController.CurrentDisplayedPanel = repairPanel;
            int remainingWood, totalWood, usedWood;
            bool workLedgerRestored = nativeReplica.RepairWork.Cost.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out remainingWood)
                && nativeReplica.RepairWork.TotalCost.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out totalWood)
                && nativeReplica.RepairWork.UsedResources.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out usedWood)
                && remainingWood == 5 && totalWood == 8 && usedWood == 3;
            float shownUsed, shownTotal;
            bool lateRepairResourcesShown = repairPanel.DisplayedUsed.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out shownUsed)
                && repairPanel.DisplayedTotal.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out shownTotal)
                && shownUsed == 5f && shownTotal == 8f;
            check("Functional structure: late-join half-completed repair restores remaining total and used native ledgers",
                workLedgerRestored && lateRepairResourcesShown && nativeReplica.RepairWork.Progress == 0.5f
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 0,
                "work ledgers restored=" + workLedgerRestored + " resource panel restored=" + lateRepairResourcesShown);
            nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] = 5;
            var reopenedRepairPanel = new LifecycleStructure.LifecycleRepairPanel(nativeReplica);
            nativeReplica.InfoPanelController.CurrentDisplayedPanel = reopenedRepairPanel;
            check("Functional structure: first-open repair resources use host crates even when the guest holds excess crates",
                reopenedRepairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood] == 5f
                    && reopenedRepairPanel.DisplayedTotal[Gameplay.GameResources.ResourceID.res_wood] == 8f
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 5,
                "shown=" + reopenedRepairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood]);
            repairPanel = reopenedRepairPanel;
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { nativeHost };
            Call(module, "Reset"); Broadcasts.Clear();
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            nativeHost.RepairWork.Cost[Gameplay.GameResources.ResourceID.res_wood] = 4;
            nativeHost.RepairWork.UsedResources[Gameplay.GameResources.ResourceID.res_wood] = 4; Broadcasts.Clear();
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            bool repairWorkDelta = Broadcasts.Count == 1;
            Call(module, "Reset"); structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in Broadcasts) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: an open repair resource table follows authoritative work-ledger-only changes",
                repairWorkDelta && ReferenceEquals(nativeReplica.RepairWork, repairPanel._displayedWork)
                    && repairPanel.DisplayedUsed.TryGetValue(Gameplay.GameResources.ResourceID.res_wood, out shownUsed) && shownUsed == 6f
                    && repairPanel.DisplayedTotal[Gameplay.GameResources.ResourceID.res_wood] == 8f
                    && nativeReplica.RepairWork.Cost[Gameplay.GameResources.ResourceID.res_wood] == 4
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 5,
                "delta packets=" + Broadcasts.Count + " panel wood="
                    + (repairPanel.DisplayedUsed.ContainsKey(Gameplay.GameResources.ResourceID.res_wood) ? repairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood] : -1f));
            nativeReplica.RepairWork.ForceResourcesUpdate();
            check("Functional structure: later native refreshes retain host repair presentation without touching guest inventory",
                repairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood] == 6f
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 5,
                "shown=" + repairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood]);
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { nativeHost };
            Call(module, "Reset"); Broadcasts.Clear();
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            nativeHost.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] = 3; Broadcasts.Clear();
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            bool repairCrateDelta = Broadcasts.Count == 1;
            Call(module, "Reset"); structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in Broadcasts) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: delivered-crate-only changes update the open native repair table",
                repairCrateDelta && repairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood] == 7f
                    && repairPanel.DisplayedTotal[Gameplay.GameResources.ResourceID.res_wood] == 8f
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 5,
                "delta=" + Broadcasts.Count + " shown=" + repairPanel.DisplayedUsed[Gameplay.GameResources.ResourceID.res_wood]);
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { nativeHost };
            nativeHost.RepairWork.DeleteWork(); packets = Call(module, "Baseline");
            var repairWorker = new LifecycleStructure.MirrorWorker();
            nativeReplica.RepairWork._workers.Add(repairWorker); nativeReplica.RepairWork._workersWorking.Add(repairWorker);
            LifecycleStructure.LifecycleRepair retiredRepair = nativeReplica.RepairWork;
            structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: mirrored repair cancellation never refunds host consumption or host delivered crates locally",
                nativeReplica.Cancellations == 1 && nativeReplica.RefundedResources == 0
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 5,
                "cancellations=" + nativeReplica.Cancellations + " refunds=" + nativeReplica.RefundedResources);
            check("Functional structure: retiring a repair display does not unassign a resident's native work",
                repairWorker.UnassignCalls == 0 && retiredRepair._workers.Count == 0 && retiredRepair._workersWorking.Count == 0,
                "unassign=" + repairWorker.UnassignCalls + " roster=" + retiredRepair._workers.Count + " working=" + retiredRepair._workersWorking.Count);
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { nativeHost };
            nativeHost.StateMachine.ChangeTo(StateKind.Completed); nativeHost.Health.SetHp(100f);
            nativeHost.RepairCost.Clear(); packets = Call(module, "Baseline");
            structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: repairing completion preserves gate activation and clears refunded repair cost",
                nativeReplica.IsDone && nativeReplica.TryOpenDoor() && nativeReplica.CompletionCallbacks == 1
                    && nativeReplica.RepairCost.Count == 0 && nativeReplica.DisplayedRepairWood == 0f
                    && nativeReplica.RefundedResources == 0
                    && nativeReplica.ResourceCrates[Gameplay.GameResources.ResourceID.res_wood] == 5,
                "callbacks=" + nativeReplica.CompletionCallbacks + " gate opens=" + nativeReplica.OpenTransitions);

            nativeHost = new TowerLifecycleStructure("native-tower"); nativeHost.StartRepairing();
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { nativeHost.Id, "p1" } });
            Call(module, "Reset"); Set(module, "GuestMode", (Func<bool>)(() => false));
            structures = new List<object> { nativeHost }; packets = Call(module, "Baseline");
            nativeReplica = new TowerLifecycleStructure(nativeHost.Id); nativeReplica.StartConstruction();
            var constructionWorker = new LifecycleStructure.MirrorWorker();
            nativeReplica.BuildStructureWork._workers.Add(constructionWorker); nativeReplica.BuildStructureWork._workersWorking.Add(constructionWorker);
            LifecycleStructure.Construction retiredConstruction = nativeReplica.BuildStructureWork;
            structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: native tower completion initializes storage capacity before entering repair",
                nativeReplica.IsRepairing && nativeReplica.Capacity == 40 && nativeReplica.CompletionCallbacks == 1,
                "capacity=" + nativeReplica.Capacity + " callbacks=" + nativeReplica.CompletionCallbacks);
            check("Functional structure: fallback construction completion clears display workers before the native transition",
                constructionWorker.UnassignCalls == 0 && retiredConstruction._workers.Count == 0 && retiredConstruction._workersWorking.Count == 0,
                "unassign=" + constructionWorker.UnassignCalls + " roster=" + retiredConstruction._workers.Count + " working=" + retiredConstruction._workersWorking.Count);

            nativeHost = new FarmLifecycleStructure("native-farm");
            nativeHost.ProductionWork.BeginCycle(4f); nativeHost.StartRepairing();
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { nativeHost.Id, "p1" } });
            Call(module, "Reset"); Set(module, "GuestMode", (Func<bool>)(() => false));
            structures = new List<object> { nativeHost }; packets = Call(module, "Baseline");
            nativeReplica = new FarmLifecycleStructure(nativeHost.Id); nativeReplica.StartConstruction();
            structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: native farm completion binds the crop visualization before mirrored production progress",
                nativeReplica.IsRepairing && nativeReplica.CropProgress == 0.4f && nativeReplica.CompletionCallbacks == 1,
                "crop progress=" + nativeReplica.CropProgress + " callbacks=" + nativeReplica.CompletionCallbacks);

            nativeHost.ProductionWork.SetProductionLimit(0f); nativeHost.StateMachine.ChangeTo(StateKind.Depleted);
            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { nativeHost };
            packets = Call(module, "Baseline");
            nativeReplica = new LifecycleStructure(nativeHost.Id); nativeReplica.StartConstruction();
            Call(module, "Reset"); structures = new List<object> { nativeReplica };
            Set(module, "GuestMode", (Func<bool>)(() => true));
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending"); Call(module, "ApplyPending");
            int pendingStructures = ((IDictionary)module.GetField("Pending", Static).GetValue(null)).Count;
            check("Functional structure: late-join depleted production completes initialization and drains its pending state",
                nativeReplica.StateMachine.CurrentState.StateType == StateKind.Depleted && nativeReplica.CompletionCallbacks == 1
                    && nativeReplica.ProductionWork != null && nativeReplica.ProductionWork.ProductionLimit == 0f && pendingStructures == 0,
                "state=" + nativeReplica.StateMachine.CurrentState.StateType + " callbacks="
                    + nativeReplica.CompletionCallbacks + " pending=" + pendingStructures);
            nativeReplica = new LifecycleStructure(nativeHost.Id); structures = new List<object> { nativeReplica };
            Call(module, "Reset");
            foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
            Call(module, "ApplyPending");
            check("Functional structure: existing completed production transitions to authoritative depleted without replaying construction",
                nativeReplica.StateMachine.CurrentState.StateType == StateKind.Depleted && nativeReplica.CompletionCallbacks == 0,
                "state=" + nativeReplica.StateMachine.CurrentState.StateType + " callbacks=" + nativeReplica.CompletionCallbacks);

            Set(module, "GuestMode", (Func<bool>)(() => false)); structures = new List<object> { nativeHost };
            Call(module, "Reset"); Broadcasts.Clear();
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            nativeHost.RepairCost[Gameplay.GameResources.ResourceID.res_wood] = 3.25f; Broadcasts.Clear();
            Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
            check("Functional structure: repair-ledger-only changes enter the incremental structure stream",
                Broadcasts.Count == 1, "changed packets=" + Broadcasts.Count);
            structures = new List<object> { nativeReplica }; Set(module, "GuestMode", (Func<bool>)(() => true));
            Call(module, "Reset");
            int invalidRepairCosts = 0;
            foreach (NetMessage invalid in new[]
            {
                RepairLedgerPacket(nativeHost.Id, 1, "res_wood", -1f),
                RepairLedgerPacket(nativeHost.Id, 1, "res_wood", float.NaN),
                RepairLedgerPacket(nativeHost.Id, 1, "res_missing", 1f),
                RepairLedgerPacket(nativeHost.Id, 2, "res_wood", 1f),
                RepairLedgerPacket(nativeHost.Id, 257, "res_wood", 1f)
            })
            { try { Call(module, "Receive", invalid); } catch (TargetInvocationException) { invalidRepairCosts++; } }
            Call(module, "ApplyPending");
            check("Functional structure: invalid repair ledgers are rejected before health or repair state can mutate",
                invalidRepairCosts == 5 && nativeReplica.Health.Hp == 50f && nativeReplica.RepairCost.Count == 0,
                "rejected=" + invalidRepairCosts + " hp=" + nativeReplica.Health.Hp);
            int invalidWorkCosts = 0;
            foreach (NetMessage invalid in new[]
            {
                RepairWorkPacket(nativeHost.Id, -1, 8, 3),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, "res_missing"),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, "res_wood", 2),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, "res_wood", 257),
                RepairWorkPacket(nativeHost.Id, 5, 7, 3),
                JoinStructurePackets(RepairWorkPacket(nativeHost.Id, 5, 8, 3), RepairWorkPacket(nativeHost.Id, 5, 7, 3)),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, crates: -1),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, crateResource: "res_missing"),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, crateCount: 2),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, crateCount: 257),
                RepairWorkPacket(nativeHost.Id, 5, 8, 3, crateResource: "res_ammo"),
                JoinStructurePackets(RepairWorkPacket(nativeHost.Id, 5, 8, 3), RepairWorkPacket(nativeHost.Id, 5, 8, 3, crates: -1))
            })
            { try { Call(module, "Receive", invalid); } catch (TargetInvocationException) { invalidWorkCosts++; } }
            Call(module, "ApplyPending");
            check("Functional structure: invalid native work ledgers reject the whole batch before applying an earlier valid entry",
                invalidWorkCosts == 12 && nativeReplica.Health.Hp == 50f && nativeReplica.RepairWork == null
                    && ((IDictionary)module.GetField("Pending", Static).GetValue(null)).Count == 0,
                "rejected=" + invalidWorkCosts + " hp=" + nativeReplica.Health.Hp);
            Set(module, "Active", (Func<bool>)(() => false));
            Set(module, "GuestMode", (Func<bool>)(() => false));
            object offline = Call(module, "ProductionPrefix", new ProductionPanel { _productionWork = replica.ProductionWork },
                new Bar { ProductionData = replica.ProductionWork.Data.GetProductionData("food") }, false);
            check("Functional structure: single-player native production remains untouched",
                offline is bool && (bool)offline, "native allowed=" + offline);
            UnityEngine.Object[] savedScenes;
            bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out savedScenes);
            try
            {
                var city = new List<object>();
                for (int n = 0; n < 16384; n++) city.Add(new CityStructure(n));
                var lastOwned = new Structure("large-city-owned"); city.Add(lastOwned);
                var scaffold = new Structure("large-city-scaffold");
                scaffold.StateMachine.ChangeTo(StateKind.Constructing); city.Add(scaffold);
                NetCoop.ImportStructureOwners(new Dictionary<string, string>
                    { { lastOwned.Id, "p1" }, { scaffold.Id, "p1" } });
                var scene = new Zenject.SceneContext();
                scene.Container.Values[typeof(Controllers.BuildingsController)] = new Controllers.BuildingsController { Buildings = city };
                UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
                GameBridge.ClearResolveCache(); Call(module, "Reset");
                Set(module, "Snapshot", null); Set(module, "Active", (Func<bool>)(() => true));
                Set(module, "GuestMode", (Func<bool>)(() => false)); NetCoop.Enter("p1");
                int synchronized = 0;
                foreach (NetMessage packet in (IEnumerable)Call(module, "Baseline")) synchronized += new NetReader(packet.Payload).U16();
                check("Functional structure: unclaimed city buildings cannot exhaust owned baseline slots including construction",
                    synchronized == 2, "owned baseline states=" + synchronized);
                bool edited = Accepted(NetCmd.Execute(Command(1, lastOwned.Id, "ammo", false), new NetCmd.Env()));
                check("Functional structure: owned buildings beyond a large city's unclaimed prefix remain operable",
                    edited && lastOwned.ProductionWork.ProductionData.Id == "ammo", "accepted=" + edited);
                var gate = new Structure("owned-gate"); gate.Draft.Id = "gate";
                gate.Draft.HasProductionModule = false; gate.ProductionWork = null;
                var gates = new GatesContainer(); gates.Gates.Add(gate);
                scene.Container.Values[typeof(Gameplay.ObjectOnMap.PlaceableObjectsController)] =
                    new Gameplay.ObjectOnMap.PlaceableObjectsController { GatesController = gates };
                NetCoop.ImportStructureOwners(new Dictionary<string, string> { { gate.Id, "p1" } });
                GameBridge.ClearResolveCache(); Call(module, "Reset");
                synchronized = 0;
                foreach (NetMessage packet in (IEnumerable)Call(module, "Baseline")) synchronized += new NetReader(packet.Payload).U16();
                bool gateRepaired = Accepted(NetCmd.Execute(Command(3, gate.Id, "", false), new NetCmd.Env()));
                check("Functional structure: native Gates-only collections participate in authoritative repair and baseline",
                    synchronized == 1 && gateRepaired && gate.IsRepairing,
                    "gate states=" + synchronized + " repair accepted=" + gateRepaired);
                var firstProducer = new OtherProducer("standalone-first");
                var secondProducer = new OtherProducer("standalone-second");
                Set(module, "Snapshot", (Func<List<object>>)(() => new List<object> { firstProducer, secondProducer }));
                NetCoop.ImportStructureOwners(new Dictionary<string, string>
                    { { firstProducer.GetId(), "p1" }, { secondProducer.GetId(), "p1" } });
                bool singleChanged = Accepted(NetCmd.Execute(Command(1, firstProducer.GetId(), "ammo", true), new NetCmd.Env()));
                check("Functional structure: native producers outside buildings and farmland never acquire a new bulk action",
                    singleChanged && firstProducer.ProductionWork.ProductionData.Id == "ammo"
                        && secondProducer.ProductionWork.ProductionData.Id == "food", "accepted=" + singleChanged);
                Call(module, "Reset"); Broadcasts.Clear();
                firstProducer.ProductionWork.SetProductionLimit(12f);
                Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
                Broadcasts.Clear(); firstProducer.ProductionWork.SetProductionLimit(11f);
                Call(module, "Tick", 0.25f, (Action<NetMessage>)(packet => Broadcasts.Add(packet)));
                check("Functional structure: a production-limit-only change reaches the ordinary incremental stream",
                    Broadcasts.Count == 1, "changed packets=" + Broadcasts.Count);
                firstProducer.ProductionWork.SetProductionLimit(-1f); packets = Call(module, "Baseline");
                firstProducer.ProductionWork.SetProductionLimit(50f);
                Call(module, "Reset"); Set(module, "GuestMode", (Func<bool>)(() => true));
                foreach (NetMessage packet in (IEnumerable)packets) Call(module, "Receive", packet);
                Call(module, "ApplyPending");
                check("Functional structure: unlimited native production keeps its negative-one sentinel",
                    firstProducer.ProductionWork.ProductionLimit == -1f, "limit=" + firstProducer.ProductionWork.ProductionLimit);
                bool invalidLimitRejected = false;
                var malformed = new NetMessage(NetMsg.StructureState, new NetWriter().U16(1)
                    .Text(firstProducer.GetId()).Text("workshop").Bool(true).Text("food").Text("")
                    .F32(0f).F32(0f).F32(float.NaN).U8(1).F32(0f).Bool(false).F32(50f).Build());
                try { Call(module, "Receive", malformed); } catch (TargetInvocationException) { invalidLimitRejected = true; }
                Call(module, "ApplyPending");
                check("Functional structure: malformed production limits are rejected before any mirror mutation",
                    invalidLimitRejected && firstProducer.ProductionWork.ProductionLimit == -1f
                        && firstProducer.ProductionWork.ProductionData.Id == "ammo", "rejected=" + invalidLimitRejected);
            }
            finally
            {
                if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = savedScenes;
                else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
                GameBridge.ClearResolveCache();
            }
        }
        finally
        {
            if (module != null) Call(module, "Reset");
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            Set(typeof(NetPatches), "_session", previousSession); Set(typeof(NetPatches), "_hosting", previousHosting);
            UnityEngine.Time.unscaledTime = time;
            NetCoop.ResetSaveState(); NetCoop.Enter(owner); Requests.Clear(); Broadcasts.Clear();
        }
    }

    private static NetMessage Command(byte kind, string key, string recipe, bool all)
    { return new NetMessage(NetMsg.Command, new NetWriter().U16(620).U8(24).U8(kind).Text(key).Text(recipe).Bool(all).Build()); }
    private static NetMessage RepairLedgerPacket(string key, ushort count, string resource, float amount)
    {
        var writer = new NetWriter().U16(1).Text(key).Text("workshop").Bool(false).Text("").Text("")
            .F32(0f).F32(0f).F32(0f).U8(1).F32(0f).Bool(false).F32(10f).U16(count);
        if (count < 257) for (int n = 0; n < count; n++) writer.Text(resource).F32(amount);
        return new NetMessage(NetMsg.StructureState, writer.Build());
    }
    private static NetMessage RepairWorkPacket(string key, int remaining, int total, int used, string resource = "res_wood", ushort count = 1,
        int crates = 0, string crateResource = null, ushort crateCount = 1)
    {
        var writer = new NetWriter().U16(1).Text(key).Text("workshop").Bool(false).Text("").Text("")
            .F32(0f).F32(0f).F32(0f).U8(2).F32(0.5f).Bool(true).F32(10f).U16(0).U16(count);
        if (count < 257)
        {
            for (int n = 0; n < count; n++) writer.Text(resource).I32(remaining);
            writer.U16(1).Text(resource).I32(total).U16(1).Text(resource).I32(used);
            writer.U16(crateCount);
            if (crateCount < 257) for (int n = 0; n < crateCount; n++) writer.Text(crateResource ?? resource).I32(crates);
        }
        return new NetMessage(NetMsg.StructureState, writer.Build());
    }
    private static NetMessage JoinStructurePackets(NetMessage first, NetMessage second)
    {
        byte[] payload = new byte[first.Payload.Length + second.Payload.Length - 2]; payload[0] = 2;
        Buffer.BlockCopy(first.Payload, 2, payload, 2, first.Payload.Length - 2);
        Buffer.BlockCopy(second.Payload, 2, payload, first.Payload.Length, second.Payload.Length - 2);
        return new NetMessage(NetMsg.StructureState, payload);
    }
    private static bool Accepted(NetMessage result)
    { var reader = new NetReader(result.Payload); reader.U16(); return reader.Bool(); }
    private static void Set(Type type, string name, object value)
    { FieldInfo field = type?.GetField(name, Static); if (field != null) field.SetValue(null, value); }
    private static object Call(Type type, string name, params object[] args)
    {
        if (type == null) return null;
        MethodInfo match = null;
        foreach (MethodInfo method in type.GetMethods(Static))
        {
            if (method.Name != name || method.GetParameters().Length != args.Length) continue;
            if (match != null) throw new AmbiguousMatchException(type.FullName + "." + name);
            match = method;
        }
        return match == null ? null : match.Invoke(null, args);
    }
    private sealed class UpgradedBuilding : Structure
    { public UpgradedBuilding(string id) : base(id) { } }
}

namespace Gameplay.Buildings
{
    internal class Building { }
}
