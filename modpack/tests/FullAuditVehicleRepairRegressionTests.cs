using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;
using UnityEngine;

internal static class FullAuditVehicleRepairRegressionTests
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private enum ResourceID { None, res_metal, res_wood }
    private static Type Bridge { get { return typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetVehicleRepairs"); } }
    private sealed class Health
    {
        public float Hp = 50f, MaxHp = 100f; public bool IsMax { get { return Hp >= MaxHp; } }
        public event Action OnHealthUpdated;
        public void SetHp(float hp) { Hp = hp; OnHealthUpdated?.Invoke(); }
    }
    private sealed class Group
    { public string Id = "vehicle-group"; public SeatHandler VehicleHandler; public readonly Orders OrdersHandlers = new Orders(); public readonly GroupMovement Movement = new GroupMovement(); }
    private sealed class GroupMovement
    {
        public Vector3 Position;
        public void UpdateGroupPosition(Vector3 position) { Position = position; }
    }
    private sealed class NativeMovement
    {
        public Vector3 Position;
        public int Writes;
        // Movement.CustomUpdate normally copies this into the transform. Guests skip that simulation.
        public void SetPosition(Vector3 position, bool updateOnExpedition) { Position = position; Writes++; }
    }
    private sealed class Orders
    { public Group _group; public object LastOrder; public bool Clear, CheckLoop; public void GiveOrder(object order, bool clearOrders, bool overrideClearByShifting, bool checkLoop) { LastOrder = order; Clear = clearOrders; CheckLoop = checkLoop; } }
    private sealed class Person { public string Id; public int NativeUnassigns; }
    private sealed class Purse { public string Owner; }
    private class SeatHandler
    {
        public Vehicle Vehicle, VehicleWaiting; public Group OwnerGroup; public int Departures;
        public bool CanExitVehicle = true;
        public void AssignVehicle(Vehicle vehicle, bool afterLoad) { Vehicle = vehicle; VehicleWaiting = null; vehicle.AssignOwner(OwnerGroup); }
        public void Leave(bool waiting) { Departures++; Vehicle vehicle = Vehicle ?? VehicleWaiting; if (vehicle == null) return; if (waiting) { VehicleWaiting = vehicle; vehicle.IsWaiting = true; } else { vehicle.AssignOwner(null); VehicleWaiting = null; vehicle.IsWaiting = false; } Vehicle = null; }
    }
    private sealed class Handler : SeatHandler
    {
        public void UnassignVehicle(bool waiting) { Leave(waiting); }
    }
    private sealed class CrewHandler : SeatHandler
    {
        public bool Takeover, Refuse;
        public void UnassignVehicle(bool waiting, bool allowPassengerTakeover = false)
        { Takeover = allowPassengerTakeover; if (!Refuse) Leave(waiting); }
    }
    private sealed class SquadPanel { public Group Squad { get; set; } }
    private sealed class Fleet { public readonly List<Group> Squads = new List<Group>(); }
    private class PassengerVehicle : Vehicle
    {
        public readonly HashSet<string> AdditionalSquadsIds = new HashSet<string>();
        private readonly Fleet _squadsController = new Fleet();
        public void Register(Group group) { _squadsController.Squads.Add(group); }
        public bool TryBoardSquad(Group group)
        {
            if (Owner == null || !AdditionalSquadsIds.Add(group.Id)) return false;
            group.VehicleHandler.Vehicle = this; return true;
        }
        public void UnassignPassengerSquads()
        {
            foreach (Group g in _squadsController.Squads)
                if (g.VehicleHandler.CanExitVehicle && AdditionalSquadsIds.Remove(g.Id)) g.VehicleHandler.Vehicle = null;
        }
    }
    private sealed class CrewVehicle : PassengerVehicle { }
    private sealed class NativeVehicleSnapshot
    {
        public string Id; public NativeMapObject MapObject; public bool IsDiscovered, IsWaiting; public float Hp; public int VehicleType;
        public List<object> ResourcesInTrunk;
        public NativeVehicleSnapshot() { }
        public NativeVehicleSnapshot(Vehicle vehicle) { Id = vehicle.Id; MapObject = new NativeMapObject { Position = vehicle.Position, Rotation = vehicle.transform.eulerAngles, Scale = vehicle.transform.localScale }; IsDiscovered = vehicle.IsDiscovered; IsWaiting = vehicle.IsWaiting; Hp = vehicle.Health.Hp; ResourcesInTrunk = vehicle.Trunk.ConvertToResourceQuantityList(); }
    }
    private sealed class CurrentNativeVehicleSnapshot
    {
        public string Id; public NativeMapObject MapObject; public bool IsDiscovered, IsWaiting; public float Hp, CurrentBatteryCharge; public int VehicleType;
        public List<object> ResourcesInTrunk;
        public CurrentNativeVehicleSnapshot() { }
        public CurrentNativeVehicleSnapshot(Vehicle vehicle, bool includeCargo)
        {
            Id = vehicle.Id;
            MapObject = new NativeMapObject { Position = vehicle.Position, Rotation = vehicle.transform.eulerAngles, Scale = vehicle.transform.localScale };
            IsDiscovered = vehicle.IsDiscovered; IsWaiting = vehicle.IsWaiting; Hp = vehicle.Health.Hp;
            CurrentBatteryCharge = 73f;
            if (includeCargo) ResourcesInTrunk = vehicle.Trunk.ConvertToResourceQuantityList();
        }
    }
    private sealed class NativeMapObject { public Vector3 Position, Rotation, Scale; }
    private sealed class NativeController
    {
        public readonly List<object> Vehicles; public readonly NativeFactory _vehicleFactory; public int Loads, PriorityChanges;
        public NativeController(List<object> vehicles) { Vehicles = vehicles; _vehicleFactory = new NativeFactory(); }
        public void AddVehicle(Vehicle vehicle) { Vehicles.Add(vehicle); }
        public void SetInfoToLoadedVehicle(Vehicle vehicle, NativeVehicleSnapshot snapshot)
        { Loads++; vehicle.Health.SetHp(snapshot.Hp); vehicle.Trunk.LoadResources(snapshot.ResourcesInTrunk); }
        public void SetInfoToLoadedVehicle(Vehicle vehicle, CurrentNativeVehicleSnapshot snapshot)
        { Loads++; vehicle.Health.SetHp(snapshot.Hp); vehicle.Trunk.LoadResources(snapshot.ResourcesInTrunk); }
        private void OnPriorityChange(PrioritySignal signal) { PriorityChanges++; signal.WorkBase.Priority = signal.NewPriority; }
    }
    private sealed class NativeFactory
    { public Vehicle Create(string id, int type, Vector3 position, Quaternion rotation) { var vehicle = new Vehicle { Id = id }; vehicle.transform.position = position; return vehicle; } }
    private readonly struct PrioritySignal
    { public readonly Work WorkBase; public readonly int NewPriority; public readonly bool AllBuildings; public PrioritySignal(Work work, int priority, bool all) { WorkBase = work; NewPriority = priority; AllBuildings = all; } }
    private sealed class Container
    { public readonly List<object> Resources = new List<object>(); public void Clear() { Resources.Clear(); } public List<object> ConvertToResourceQuantityList() { return new List<object>(Resources); } public void LoadResources(List<object> resources) { if (resources != null) Resources.AddRange(resources); } }
    private class Vehicle : MonoBehaviour
    {
        public string Id = "vehicle-1"; public Group Owner; public Health Health = new Health();
        public event Action<object> OnOwnerChanged; public event Action<GameObject> OnDestroyed;
        public int OrderSubscriptions { get { return (OnOwnerChanged == null ? 0 : OnOwnerChanged.GetInvocationList().Length) + (OnDestroyed == null ? 0 : OnDestroyed.GetInvocationList().Length); } }
        public string VehicleState = "Recovered"; public bool IsDiscovered = true, UnderCarWorkshop;
        public bool IsWaiting; public Work RepairWork; public int Starts, Assigns; public bool ThrowStart, ThrowAfterStart, ThrowAssign, SkipStart;
        public readonly Container Trunk = new Container(); public int Destroyed;
        private Purse _stockroomsController = new Purse { Owner = "p0" };
        public string Payer { get { return _stockroomsController.Owner; } }
        public NativeMovement Movement;
        public Vector3 Position { get { return Movement == null ? transform.position : Movement.Position; } }
        public void AssignOwner(Group owner) { Owner = owner; if (OnOwnerChanged != null) OnOwnerChanged(owner); }
        public void InitRepairWork(bool shown)
        { Starts++; if (SkipStart) return; if (ThrowStart) throw new InvalidOperationException("native repair refusal"); RepairWork = new Work(this); VehicleState = "InRepair"; if (ThrowAfterStart) throw new InvalidOperationException("native repair presentation failure"); }
        public void AssignWorkers() { Assigns++; if (ThrowAssign) throw new InvalidOperationException("native assignment callback failed"); }
        public void SetState(string state) { VehicleState = state; }
        public void SetRecoveryProgress(float progress) { }
        public void ShowInfoPanel() { }
        public void DestroyVehicle() { Destroyed++; UnityEngine.Object.Destroy(this); }
    }
    private sealed class Tanker : Vehicle { }
    private sealed class Work
    {
        private readonly Vehicle _vehicle; private readonly List<object> _workers = new List<object>();
        private int _maxWorkers = 3, _initialMaxWorkers = 3, _priority = 5;
        public readonly Dictionary<string, int> Cost = new Dictionary<string, int> { { "res_metal", 4 } };
        public Dictionary<string, int> StartingCost = new Dictionary<string, int> { { "res_metal", 4 } };
        public Dictionary<string, int> UsedResources = new Dictionary<string, int>();
        public readonly Container ResourcesContainer = new Container();
        private Purse _stockroomsController;
        public string Payer { get { return _stockroomsController.Owner; } }
        public Work(Vehicle vehicle) { _vehicle = vehicle; _stockroomsController = new Purse { Owner = vehicle.Payer }; }
        public object VehicleBeingRepaired { get { return _vehicle; } }
        public object GetRelatedStructure() { return null; }
        public Vector3 GetPosition() { return _vehicle.Position; }
        public IReadOnlyList<object> Workers { get { return _workers; } }
        public int MaxWorkers { get { return _maxWorkers; } set { _maxWorkers = value; } }
        public int InitialMaxWorkers { get { return _initialMaxWorkers; } }
        public int Priority { get { return _priority; } set { _priority = value; } }
        public bool IsDone { get; private set; } public bool CanCancel { get { return !IsDone; } }
        public float Progress { get; private set; }
        public int Deleted; public bool ThrowAfterDelete;
        public void DeleteWork() { Deleted++; IsDone = true; foreach (object worker in _workers) { Person person = worker as Person; if (person != null) person.NativeUnassigns++; } _workers.Clear(); _vehicle.RepairWork = null; _vehicle.VehicleState = "Recovered"; if (ThrowAfterDelete) throw new InvalidOperationException("native cancel presentation failure"); }
        public void SeedWorker(object person) { _workers.Add(person); }
        public void RemoveAllWorkers() { _workers.Clear(); }
        public void RemoveWorker() { if (_workers.Count > 0) _workers.RemoveAt(0); }
        public int GetTiredWorkersCount() { return 0; }
        public void SetProgress(float progress, bool invoke) { Progress = progress; }
        public void UpdateDispatcher() { }
        public void ForceResourcesUpdate() { }
        public void SetTimeRepairing(float value) { } public void SetTimeToRepair(float value) { }
        public void SetCurrentResourceTime(float value) { } public void SetConsumeResourceTime(float value) { }
        public void SetPreviousProgress(float value) { } public void SetStartHealthDiff(float value) { }
    }
    private sealed class Panel
    {
        public Vehicle _vehicle; public Work _displayedWork; public int LocalCalls;
        public void StartRepair() { LocalCalls++; if (_vehicle.Owner != null) _vehicle.Owner.VehicleHandler.Leave(false); _vehicle.InitRepairWork(true); _vehicle.AssignWorkers(); }
        public void Cancel() { LocalCalls++; _displayedWork.DeleteWork(); }
    }
    private sealed class Keys { public bool IsShifPressed; }
    private sealed class WorkPanel
    { public Work _work; public readonly Keys _gameKeysController = new Keys(); public bool _isAlarm; private void OnPriorityPressed(int priority, bool leftButton) { } }
    private static object Call(string name, params object[] args)
    { MethodInfo method = Bridge == null ? null : Bridge.GetMethod(name, Static); return method == null ? null : method.Invoke(null, args); }
    private static void Set(string name, object value)
    { FieldInfo field = Bridge == null ? null : Bridge.GetField(name, Static); if (field != null) field.SetValue(null, value); }
    private static void Click(Panel panel, bool cancel)
    { bool run = Convert.ToBoolean(Call(cancel ? "CancelFromPanel" : "StartFromPanel", panel) ?? true); if (run) { if (cancel) panel.Cancel(); else panel.StartRepair(); } }
    private static string Execute(byte kind, string key, int generation = 0, byte workKind = 0, int amount = 1, int groupHandle = 0)
    {
        if (Bridge == null) return "missing authority route";
        Type intentType = Bridge.GetNestedType("Intent"); object intent = Activator.CreateInstance(intentType);
        intentType.GetField("Kind").SetValue(intent, kind); intentType.GetField("Key").SetValue(intent, key);
        intentType.GetField("Generation").SetValue(intent, generation);
        intentType.GetField("WorkKind").SetValue(intent, workKind); intentType.GetField("Amount").SetValue(intent, amount);
        intentType.GetField("GroupHandle").SetValue(intent, groupHandle);
        return Call("Execute", intent) as string;
    }
    private static void CheckCrew(Action<string, bool, string> check, List<object> vehicles)
    {
        var driver = new Group { Id = "crew-driver" };
        var passenger = new Group { Id = "crew-passenger", VehicleHandler = new CrewHandler() };
        var car = new CrewVehicle { Id = "occupied-car", Owner = driver };
        var handler = new CrewHandler { OwnerGroup = driver, Vehicle = car };
        driver.VehicleHandler = handler;
        NetCoop.NoteSquadOwner(NetHost.HandleOf(driver), "p1");
        vehicles.Add(car); car.Register(passenger); car.TryBoardSquad(passenger);
        var squadPanel = new SquadPanel { Squad = driver };
        Set("GuestMode", (Func<bool>)(() => true));
        int before = Captured.Count;
        bool run = Convert.ToBoolean(Call("StartFromSquad", squadPanel) ?? true);
        var request = Captured.Count == before + 1 ? Captured[before] as NetVehicleRepairs.Intent : null;
        check("Vehicle repair: occupied squad button routes the exact vehicle once before guest dismount",
            !run && request != null && request.Key == car.Id && request.Kind == NetVehicleRepairs.Start
            && handler.Departures == 0 && car.Starts == 0, "original=" + run + " sent=" + (Captured.Count - before));
        Set("Active", (Func<bool>)(() => false));
        check("Vehicle repair: solo squad button retains the native path", Equals(Call("StartFromSquad", squadPanel), true), null);
        Set("Active", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => false));
        passenger.VehicleHandler.CanExitVehicle = false;
        string error = Execute(1, car.Id);
        check("Vehicle repair: unable passenger blocks work before the driver gets out", error != null && car.Starts == 0
            && handler.Departures == 0 && car.Owner == driver && passenger.VehicleHandler.Vehicle == car, error);
        passenger.VehicleHandler.CanExitVehicle = true; handler.Refuse = true;
        error = Execute(1, car.Id);
        check("Vehicle repair: a silent driver refusal cannot start work", error != null && car.Starts == 0 && car.Owner == driver, error);
        handler.Refuse = false; car.SkipStart = true;
        error = Execute(1, car.Id);
        check("Vehicle repair: a skipped native start reseats the crew and restores the payer", error != null && car.Starts == 1
            && car.Owner == driver && handler.Vehicle == car && passenger.VehicleHandler.Vehicle == car && car.Payer == "p0", error);
        car.SkipStart = false;
        error = Execute(1, car.Id);
        check("Vehicle repair: current game dismounts driver and passengers without promoting a new owner", error == null
            && car.Owner == null && handler.Vehicle == null && !handler.Takeover && car.AdditionalSquadsIds.Count == 0
            && passenger.VehicleHandler.Vehicle == null && car.RepairWork != null && car.Assigns == 1 && car.Payer == "p1", error);
        vehicles.Remove(car);
        Set("GuestMode", (Func<bool>)(() => true));
        var blocked = new Vehicle(); handler.AssignVehicle(blocked, true); handler.Refuse = true;
        bool deferred = Equals(Call("MirrorOwner", blocked, null, false), false) && blocked.Owner == driver && handler.Vehicle == blocked;
        handler.Refuse = false;
        check("Vehicle repair: a blocked replica dismount stays pending until the handler releases the vehicle",
            deferred && Equals(Call("MirrorOwner", blocked, null, false), true) && blocked.Owner == null && handler.Vehicle == null, null);
        foreach (SeatHandler seat in new SeatHandler[] { new Handler(), new CrewHandler() })
        {
            var replica = new Vehicle(); driver.VehicleHandler = seat; seat.OwnerGroup = driver;
            bool waiting = false; string failure = null;
            try
            {
                Call("MirrorOwner", replica, driver, true);
                waiting = seat.VehicleWaiting == replica && replica.Owner == driver && seat.Vehicle == null;
                Call("MirrorOwner", replica, null, false);
            }
            catch (TargetInvocationException e) { failure = e.InnerException.Message; }
            check("Vehicle repair: guest mirrors waiting then abandonment on " + seat.GetType().Name,
                waiting && seat.VehicleWaiting == null && replica.Owner == null && failure == null, failure);
        }
        Set("GuestMode", (Func<bool>)(() => false));
    }
    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        if (Bridge != null) foreach (FieldInfo field in Bridge.GetFields(Static)) if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        IDictionary instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
        IDictionary timestamps = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
        var oldTypes = Copy(types); var oldInstances = Copy(instances); var oldTimes = Copy(timestamps);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Static); object oldCount = assemblyCount.GetValue(null);
        var squadOwners = (IDictionary)typeof(NetCoop).GetField("SquadOwner", Static).GetValue(null);
        var oldOwners = new Dictionary<object, object>(); foreach (DictionaryEntry e in squadOwners) oldOwners[e.Key] = e.Value;
        var purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null);
        var oldPurses = new Dictionary<object, object>(); foreach (DictionaryEntry e in purses) oldPurses[e.Key] = e.Value;
        string keep = NetCoop.CurrentOwner;
        try
        {
            Call("Reset"); var vehicle = new Vehicle(); var group = new Group();
            group.VehicleHandler = new Handler { Vehicle = vehicle, OwnerGroup = group }; vehicle.Owner = group; NetCoop.NoteSquadOwner(NetHost.HandleOf(group), "p1");
            Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true); seatType.GetField("Native").SetValue(seat, true);
            seatType.GetField("Controller").SetValue(seat, new Purse { Owner = "p1" }); purses["p1"] = seat;
            var vehicles = new List<object> { vehicle }; Set("Snapshot", (Func<List<object>>)(() => vehicles));
            var controller = new NativeController(vehicles);
            types["VehicleSerialized"] = typeof(NativeVehicleSnapshot); types["Controllers.VehiclesController"] = typeof(NativeController); types["Gameplay.GameResources.ResourceID"] = typeof(ResourceID);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length); instances[typeof(NativeController)] = controller; timestamps[typeof(NativeController)] = Time.unscaledTime;
            types["Gameplay.Units.Workers.WorkSystem.WorkController"] = typeof(NativeController);
            Set("Active", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => true));
            Set("CanSend", (Func<bool>)(() => true)); Set("MySeat", (Func<string>)(() => "p1"));
            int sent = 0;
            if (Bridge != null)
            {
                Type action = typeof(Action<>).MakeGenericType(Bridge.GetNestedType("Intent"));
                MethodInfo capture = typeof(FullAuditVehicleRepairRegressionTests).GetMethod("Capture", Static);
                Set("Submit", Delegate.CreateDelegate(action, capture));
            }
            Captured.Clear(); var panel = new Panel { _vehicle = vehicle }; Click(panel, false); sent = Captured.Count;
            check("Vehicle repair: guest native repair click sends one intent before unassigning the squad",
                sent == 1 && panel.LocalCalls == 0 && vehicle.Starts == 0 && ReferenceEquals(vehicle.Owner, group),
                "sent=" + sent + " native=" + panel.LocalCalls + " ownerRetained=" + ReferenceEquals(vehicle.Owner, group));
            // Restore the red-path native mutation so the independent cases share the same inputs.
            vehicle.Owner = group; vehicle.RepairWork = null; vehicle.VehicleState = "Recovered"; vehicle.Starts = vehicle.Assigns = 0;
            Set("CanSend", (Func<bool>)(() => false)); Click(panel, false);
            check("Vehicle repair: a guest without a synchronized world cannot mutate or enqueue a repair",
                vehicle.Starts == 0 && Captured.Count == sent, "starts=" + vehicle.Starts + " sent=" + Captured.Count);
            check("Vehicle repair: native saved repair creation remains available while the guest scene is loading",
                Equals(Call("MutationPrefix"), true), "WorkSerializer requires InitRepairWork before baseline readiness");
            Set("CanSend", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => false)); NetCoop.Enter("p1");
            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", Static);
            object previousSaveConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                string refusal = Execute(1, vehicle.Id);
                check("Vehicle repair: direct native repair start is refused during an in-flight save",
                    GameplayPersistence.NativeSaveInProgress && refusal != null && vehicle.Starts == 0
                        && vehicle.RepairWork == null && ReferenceEquals(vehicle.Owner, group),
                    "refusal=" + refusal + " starts=" + vehicle.Starts + " ownerRetained=" + ReferenceEquals(vehicle.Owner, group));
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, previousSaveConfig);
                vehicle.Owner = group; group.VehicleHandler.Vehicle = vehicle;
                vehicle.RepairWork = null; vehicle.VehicleState = "Recovered"; vehicle.Starts = vehicle.Assigns = 0;
            }
            string error = Execute(1, vehicle.Id);
            check("Vehicle repair: host performs the requesting colony's native repair and retains ownership after dismount",
                error == null && vehicle.Starts == 1 && vehicle.Assigns == 1 && vehicle.Owner == null
                    && Equals(Call("OwnerOf", vehicle), "p1") && Equals(Call("OwnerOfWork", vehicle.RepairWork), "p1"),
                "error=" + error + " starts=" + vehicle.Starts + " assigned=" + vehicle.Assigns);
            check("Vehicle repair: vehicle and repair consumers are bound to the requesting purse", vehicle.Payer == "p1", "payer=" + vehicle.Payer);
            object work = vehicle.RepairWork; NetCoop.Enter("p0"); error = Execute(2, vehicle.Id, 1);
            check("Vehicle repair: another colony cannot cancel an owner's repair",
                error != null && ReferenceEquals(vehicle.RepairWork, work), error);
            NetCoop.Enter("p1"); error = Execute(2, vehicle.Id, int.MaxValue);
            check("Vehicle repair: an old panel generation cannot cancel a replacement task",
                error != null && ReferenceEquals(vehicle.RepairWork, work), error);
            int currentGeneration = Convert.ToInt32(Call("Generation", vehicle, work));
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            types["Gameplay.Units.Workers.WorkSystem.WorkController"] = typeof(NativeController);
            instances[typeof(NativeController)] = controller; timestamps[typeof(NativeController)] = Time.unscaledTime;
            error = Execute(4, vehicle.Id, currentGeneration, 7, 2);
            check("Vehicle repair: priority uses native reassign logic rather than only editing its label",
                error == null && controller.PriorityChanges == 1 && vehicle.RepairWork.Priority == 2, "priorityCalls=" + controller.PriorityChanges + " error=" + error);
            var replacement = new Vehicle { Id = "vehicle-failing", ThrowStart = true, Owner = group }; vehicles.Add(replacement);
            group.VehicleHandler.Vehicle = replacement; error = Execute(1, replacement.Id);
            check("Vehicle repair: a native start failure returns a refusal and does not report a running task",
                error != null && replacement.RepairWork == null, error);
            check("Vehicle repair: a failed native start restores the squad's vehicle binding",
                ReferenceEquals(replacement.Owner, group) && ReferenceEquals(group.VehicleHandler.Vehicle, replacement), "nativeOwnerRestored=" + ReferenceEquals(replacement.Owner, group));
            var tailFailure = new Vehicle { Id = "vehicle-tail-callback", ThrowAssign = true }; vehicles.Add(tailFailure);
            error = Execute(1, tailFailure.Id);
            check("Vehicle repair: worker callback failure cannot falsely reject an already committed repair",
                error == null && tailFailure.RepairWork != null && Equals(Call("OwnerOfWork", tailFailure.RepairWork), "p1"), error);
            CheckCrew(check, vehicles);
            vehicle.RepairWork = new Work(vehicle); panel._displayedWork = vehicle.RepairWork;
            Set("GuestMode", (Func<bool>)(() => true)); int count = Captured.Count; Click(panel, true);
            check("Vehicle repair: guest cancel requests the host without deleting the displayed native task",
                Captured.Count == count + 1 && panel._displayedWork.Deleted == 0 && vehicle.RepairWork != null,
                "sent=" + Captured.Count + " deleted=" + panel._displayedWork.Deleted);
            Set("GuestMode", (Func<bool>)(() => false));
            var ownerMap = Call("ExportOwners") as IDictionary; Call("Reset");
            if (ownerMap != null) Call("ImportOwners", ownerMap); vehicle.Owner = null;
            check("Vehicle repair: stable vehicle ownership survives sidecar roundtrip while the native owner is null",
                Equals(Call("OwnerOf", vehicle), "p1"), "owner=" + Call("OwnerOf", vehicle));
            var invalidOwners = new Dictionary<string, string>(); for (int i = 0; i < 16385; i++) invalidOwners["invalid-" + i] = "p0";
            try { Call("ImportOwners", invalidOwners); } catch (TargetInvocationException) { }
            check("Vehicle repair: rejected sidecar ownership import leaves the prior valid owners intact", Equals(Call("OwnerOf", vehicle), "p1"), "owner=" + Call("OwnerOf", vehicle));
            if (ownerMap != null) Call("ImportOwners", ownerMap);
            Set("GuestMode", (Func<bool>)(() => false));
            vehicle.transform.position = new Vector3(12f, 2f, 30f);
            vehicle.transform.eulerAngles = new Vector3(0f, 90f, 0f);
            vehicle.transform.localScale = new Vector3(2f, 3f, 4f);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            types["VehicleSerialized"] = typeof(NativeVehicleSnapshot); types["Controllers.VehiclesController"] = typeof(NativeController); types["Gameplay.GameResources.ResourceID"] = typeof(ResourceID);
            instances[typeof(NativeController)] = controller; timestamps[typeof(NativeController)] = Time.unscaledTime;
            IList messages = new List<NetMessage>(); bool baselineEncoded = true; string baselineError = "none";
            try
            {
                var stream = Call("BaselineStream") as IEnumerable;
                if (stream != null) foreach (object message in stream) if (message != null) messages.Add(message);
            }
            catch (Exception serializationError) { baselineEncoded = false; baselineError = serializationError.GetType().Name; }
            NetMessage hostState = messages.Count > 1 ? messages[1] as NetMessage : null;
            bool finiteVectors = false;
            try
            {
                var reader = new NetReader(hostState.Payload); reader.U8(); reader.Text(); reader.Text(); reader.I32();
                JObject native = JObject.Parse(reader.Text());
                JToken position = native["MapObject"]["Position"], rotation = native["MapObject"]["Rotation"], scale = native["MapObject"]["Scale"];
                finiteVectors = (float)position["x"] == 12f && (float)position["y"] == 2f && (float)position["z"] == 30f
                    && (float)rotation["y"] == 90f && (float)scale["x"] == 2f && (float)scale["y"] == 3f && (float)scale["z"] == 4f
                    && position["normalized"] == null && position["magnitude"] == null
                    && (string)native["Id"] == vehicle.Id && (float)native["Hp"] == vehicle.Health.Hp;
            }
            catch (Exception) { }
            check("Vehicle repair: the world baseline encodes native position, rotation and scale without traversing computed vector properties",
                baselineEncoded && finiteVectors,
                "encoded=" + baselineEncoded + " vectors=" + finiteVectors + " error=" + baselineError);
            check("Vehicle repair: baseline carries start and end markers around each native vehicle",
                baselineEncoded && messages.Count == vehicles.Count + 2 && ((NetMessage)messages[0]).Payload[0] == 0
                    && ((NetMessage)messages[messages.Count-1]).Payload[0] == 2, "messages=" + messages.Count);
            var guestVehicle = new Vehicle { Id = vehicle.Id, Health = new Health { Hp = 9f }, Movement = new NativeMovement() };
            vehicles.Clear(); vehicles.Add(guestVehicle); Set("GuestMode", (Func<bool>)(() => true));
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            types["VehicleSerialized"] = typeof(NativeVehicleSnapshot); types["Controllers.VehiclesController"] = typeof(NativeController); types["Gameplay.GameResources.ResourceID"] = typeof(ResourceID);
            Call("Receive", messages[0]);
            if (hostState != null) Call("Receive", hostState);
            Call("Receive", messages[messages.Count - 1]);
            check("Vehicle repair: guest rebuilds native repair progress and owner from the host baseline",
                guestVehicle.RepairWork != null && guestVehicle.Health.Hp == vehicle.Health.Hp
                    && guestVehicle.Position.x == 12f && guestVehicle.transform.position.x == 12f && guestVehicle.transform.position.z == 30f
                    && guestVehicle.transform.localScale.x == 2f && guestVehicle.transform.localScale.z == 4f
                    && Equals(Call("OwnerOf", guestVehicle), "p1"),
                "work=" + (guestVehicle.RepairWork != null) + " hp=" + guestVehicle.Health.Hp
                    + " position=" + guestVehicle.transform.position.x + "," + guestVehicle.transform.position.z
                    + " scale=" + guestVehicle.transform.localScale.x + "," + guestVehicle.transform.localScale.z);
            int loads = controller.Loads; bool rejected = false;
            if (hostState != null) try { byte[] bad = new byte[hostState.Payload.Length-1]; Array.Copy(hostState.Payload, bad, bad.Length); Call("Receive", new NetMessage(hostState.Type, bad)); } catch (TargetInvocationException) { rejected = true; }
            check("Vehicle repair: truncated state is rejected before any native vehicle mutation", rejected && controller.Loads == loads, "rejected=" + rejected + " loads=" + controller.Loads);
            CheckGuestMotion(check, guestVehicle, hostState);
            Set("GuestMode", (Func<bool>)(() => false)); vehicles.Clear(); vehicles.Add(new Tanker { Id = "native-derived-cistern" });
            bool subtype = true; int subtypeMessages = 0;
            try { foreach (object message in (IEnumerable)Call("BaselineStream")) if (message != null) subtypeMessages++; } catch (Exception) { subtype = false; }
            check("Vehicle repair: native derived vehicle types retain the base VehicleSerialized contract", subtype && subtypeMessages == 3, "baselineCompleted=" + subtype + " messages=" + subtypeMessages);
            vehicles.Clear(); vehicles.Add(new Vehicle { Id = "current-snapshot" });
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            types["VehicleSerialized"] = typeof(CurrentNativeVehicleSnapshot);
            types["Controllers.VehiclesController"] = typeof(NativeController);
            instances[typeof(NativeController)] = controller; timestamps[typeof(NativeController)] = Time.unscaledTime;
            bool currentSnapshot = true; int currentMessages = 0; string currentError = "none";
            try { foreach (object message in (IEnumerable)Call("BaselineStream")) if (message != null) currentMessages++; }
            catch (Exception currentFailure) { currentSnapshot = false; currentError = currentFailure.GetType().Name; }
            check("Vehicle repair: the current VehicleSerialized(Vehicle, bool) constructor carries battery-bearing snapshots",
                currentSnapshot && currentMessages == 3, "completed=" + currentSnapshot + " messages=" + currentMessages + " error=" + currentError);
            RunLifecycle(check, types, instances, timestamps, assemblyCount, controller, vehicles, group);
            Call("Reset");
            check("Vehicle repair: changing worlds clears retained vehicle identities", Call("OwnerOf", vehicle) == null, "old world ownership must not survive reset");
        }
        finally
        {
            Call("Reset"); foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
                squadOwners.Clear(); foreach (var pair in oldOwners) squadOwners[pair.Key] = pair.Value;
                purses.Clear(); foreach (var pair in oldPurses) purses[pair.Key] = pair.Value; NetCoop.Enter(keep); Captured.Clear();
                Restore(types, oldTypes); Restore(instances, oldInstances); Restore(timestamps, oldTimes); assemblyCount.SetValue(null, oldCount);
        }
    }
    private static readonly List<object> Captured = new List<object>();
    private static void CheckGuestMotion(Action<string, bool, string> check, Vehicle replica, NetMessage state)
    {
        float now = Time.unscaledTime;
        try
        {
            var movement = replica.Movement;
            movement.Position = replica.transform.position = new Vector3(112, 2, 30);
            Call("Receive", state);
            bool snapped = replica.Position.x == 12 && replica.transform.position.x == 12;
            Time.unscaledTime += .125f; Call("Tick");
            check("Vehicle repair: large corrections never rewind the model or native position on the next tick",
                snapped && replica.Position.x == 12 && replica.transform.position.x == 12,
                "native=" + replica.Position.x + " visible=" + replica.transform.position.x);
            movement.Position = replica.transform.position = new Vector3(4, 2, 30);
            Call("Receive", state);
            Time.unscaledTime += .125f; Call("Tick");
            check("Vehicle repair: short moves interpolate the visible model with native simulation disabled",
                replica.Position.x == 8 && replica.transform.position.x == 8, "native=" + replica.Position.x + " visible=" + replica.transform.position.x);
            Time.unscaledTime += .125f; Call("Tick");
            int writes = movement.Writes;
            Call("Receive", state);
            for (int i = 0; i < 60; i++) { Time.unscaledTime += .02f; Call("Tick"); }
            check("Vehicle repair: parked vehicles settle exactly and then stop receiving per-frame native movement calls",
                replica.Position.x == 12 && replica.transform.position.x == 12 && movement.Writes == writes,
                "redundant writes=" + (movement.Writes - writes));
            var group = new Group(); replica.Owner = group;
            replica.IsWaiting = false; Call("Move", replica, new Vector3(25, 0, 0));
            replica.IsWaiting = true; Call("Move", replica, new Vector3(30, 0, 0));
            check("Vehicle repair: the seated squad follows motion but a dismounted squad is not teleported to its waiting vehicle",
                group.Movement.Position.x == 25 && replica.Position.x == 30, "group=" + group.Movement.Position.x);
            replica.Owner = null;
            Call("HideForVision", replica.Id);
            check("Vehicle repair: a settled vehicle can still be removed when it leaves guest vision",
                replica.Destroyed == 1 && replica.RepairWork == null && Call("OwnerOf", replica) == null, "destroyed=" + replica.Destroyed);
        }
        finally { Time.unscaledTime = now; }
    }
    private static void RunLifecycle(Action<string, bool, string> check, IDictionary types, IDictionary instances, IDictionary timestamps, FieldInfo assemblyCount, NativeController controller, List<object> vehicles, Group group)
    {
        FieldInfo bound = typeof(NetUnits).GetField("_bound", Static); object oldBound = bound.GetValue(null);
        IDictionary people = (IDictionary)typeof(NetUnits).GetField("Index", Static).GetValue(null); var oldPeople = Copy(people);
        try
        {
            Call("Reset"); Set("GuestMode", (Func<bool>)(() => true)); Call("Tick");
            Set("GuestMode", (Func<bool>)(() => false)); NetCoop.Enter("p1");
            Action prepare = () => { assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length); types["VehicleSerialized"] = typeof(NativeVehicleSnapshot); types["Controllers.VehiclesController"] = typeof(NativeController); types["Gameplay.GameResources.ResourceID"] = typeof(ResourceID); types["Gameplay.Units.Orders.TakeVehicleOrder"] = typeof(Gameplay.Units.Orders.TakeVehicleOrder); instances[typeof(NativeController)] = controller; timestamps[typeof(NativeController)] = Time.unscaledTime; };
            prepare(); var host = new Vehicle { Id = "lifecycle-vehicle" }; host.InitRepairWork(false);
            host.transform.eulerAngles = new Vector3(0f, 90f, 0f);
            host.RepairWork.ResourcesContainer.Resources.Add("repair-crate"); host.Trunk.Resources.Add("trunk-crate");
            var person = new Person { Id = "repair-worker" }; host.RepairWork.SeedWorker(person); host.RepairWork.SetProgress(.4f, false);
            vehicles.Clear(); vehicles.Add(host); Call("ImportOwners", new Dictionary<string, string> { { host.Id, "p1" } });
            NetMessage state = Call("Pack", Call("Describe", host)) as NetMessage;
            var replica = new Vehicle { Id = host.Id }; vehicles.Clear(); vehicles.Add(replica);
            bound.SetValue(null, true); people[person.Id] = person; Set("GuestMode", (Func<bool>)(() => true)); prepare();
            Call("Receive", state); prepare(); Call("Receive", state);
            check("Vehicle repair: existing vehicle replicas apply the native snapshot orientation", replica.transform.eulerAngles.y == 90f, "yaw=" + replica.transform.eulerAngles.y);
            check("Vehicle repair: repeated native snapshots replace trunk and repair resources without multiplication", replica.Trunk.Resources.Count == 1 && replica.RepairWork.ResourcesContainer.Resources.Count == 1, "trunk=" + replica.Trunk.Resources.Count + " repair=" + replica.RepairWork.ResourcesContainer.Resources.Count);
            check("Vehicle repair: repeated worker rosters contain each host worker once and retain progress", replica.RepairWork.Workers.Count == 1 && ReferenceEquals(replica.RepairWork.Workers[0], person) && replica.RepairWork.Progress == .4f, "workers=" + replica.RepairWork.Workers.Count + " progress=" + replica.RepairWork.Progress);
            people.Remove(person.Id); prepare(); Call("Receive", state);
            check("Vehicle repair: a worker arriving after its vehicle remains pending without inventing a resident", replica.RepairWork.Workers.Count == 0 && ((IDictionary)Bridge.GetField("Pending", Static).GetValue(null)).Count == 1, "workers=" + replica.RepairWork.Workers.Count);
            people[person.Id] = person; prepare(); Call("Tick");
            check("Vehicle repair: late worker identities complete the roster without appending delivered resources", replica.RepairWork.Workers.Count == 1 && replica.RepairWork.ResourcesContainer.Resources.Count == 1 && ((IDictionary)Bridge.GetField("Pending", Static).GetValue(null)).Count == 0, "workers=" + replica.RepairWork.Workers.Count + " repair=" + replica.RepairWork.ResourcesContainer.Resources.Count + " pending=" + ((IDictionary)Bridge.GetField("Pending", Static).GetValue(null)).Count);
            Work retired = replica.RepairWork; Call("Receive", new NetMessage(31, new NetWriter().U8(3).Text(host.Id).Build()));
            check("Vehicle repair: authoritative vehicle deletion retires its repair before destroying the native object", replica.Destroyed == 1 && retired.Deleted == 1 && retired.Workers.Count == 0 && replica.RepairWork == null, "destroyed=" + replica.Destroyed + " retired=" + retired.Deleted);
            check("Vehicle repair: removing a guest display roster cannot unassign residents from their actual local work", person.NativeUnassigns == 0, "nativeUnassigns=" + person.NativeUnassigns);
            vehicles.Clear(); prepare(); Call("Receive", state);
            replica = vehicles.Count == 0 ? null : vehicles[0] as Vehicle;
            check("Vehicle repair: missing replicas are created through the native vehicle factory", replica != null && replica.Id == host.Id && replica.RepairWork != null && replica.Trunk.Resources.Count == 1, "created=" + (replica != null));
            people.Remove(person.Id); prepare(); Call("Receive", state);
            Call("Receive", new NetMessage(31, new NetWriter().U8(0).Build())); Call("Receive", new NetMessage(31, new NetWriter().U8(2).Build()));
            people[person.Id] = person; prepare(); Call("Tick"); int live = 0; foreach (object candidate in vehicles) if (GameBridge.Alive(candidate)) live++;
            check("Vehicle repair: a newer empty baseline cannot resurrect an old pending vehicle", live == 0 && ((IDictionary)Bridge.GetField("Pending", Static).GetValue(null)).Count == 0 && Call("OwnerOf", replica) == null, "live=" + live + " pending=" + ((IDictionary)Bridge.GetField("Pending", Static).GetValue(null)).Count);
            Call("Reset"); Set("GuestMode", (Func<bool>)(() => false)); vehicles.Clear(); vehicles.Add(host); host.RepairWork = null; prepare();
            var published = new List<NetMessage>(); Set("Publish", (Action<NetMessage>)(message => published.Add(message)));
            foreach (object ignored in (IEnumerable)Call("BaselineStream")) { } vehicles.Clear(); prepare(); Call("Tick");
            check("Vehicle repair: vehicles removed after baseline and before the first delta produce a tombstone", published.Count == 1 && published[0].Payload[0] == 3, "published=" + published.Count); Set("Publish", null);

            Call("Reset"); vehicles.Clear();
            var fleetOwners = new Dictionary<string, string>();
            for (int i = 0; i < 40; i++)
            {
                string id = "hot-vehicle-" + i;
                vehicles.Add(new Vehicle { Id = id }); fleetOwners[id] = "p1";
            }
            Call("ImportOwners", fleetOwners); prepare(); published.Clear();
            Set("Publish", (Action<NetMessage>)(message => published.Add(message)));
            float hotOldTime = Time.unscaledTime, hotOldDelta = Time.unscaledDeltaTime;
            FieldInfo frameTime = typeof(FrameBudget).GetField("_smoothMs", Static);
            object previousFrame = frameTime.GetValue(null);
            bool hotSent;
            try
            {
                frameTime.SetValue(null, 16f);
                Time.unscaledTime = 80f; Time.unscaledDeltaTime = .25f;
                Call("Tick"); published.Clear();
                ((Vehicle)vehicles[39]).Health.SetHp(18f);
                Time.unscaledTime += .25f; Call("Tick");
                hotSent = false;
                foreach (NetMessage message in published)
                {
                    if (message.Type != 31 || message.Payload.Length == 0 || message.Payload[0] != 1) continue;
                    var reader = new NetReader(message.Payload); reader.U8();
                    if (reader.Text() == "hot-vehicle-39") { hotSent = true; break; }
                }
                int hotCount = published.Count;
                check("Vehicle repair scale: a health change prioritizes that vehicle ahead of the fixed idle cursor",
                    hotSent && hotCount <= 16, "hotSent=" + hotSent + " published=" + hotCount);
                Call("Reset"); Call("ImportOwners", fleetOwners);
                frameTime.SetValue(null, 35f);
                ((Vehicle)vehicles[38]).Health.SetHp(100f);
                var delivered = new HashSet<string>();
                int peak = 0;
                for (int tick = 0; tick < 22; tick++)
                {
                    for (int i = 0; i < 18; i++) ((Vehicle)vehicles[i]).Health.SetHp(10f + tick);
                    published.Clear(); Time.unscaledTime += .25f; Call("Tick");
                    peak = Math.Max(peak, published.Count);
                    foreach (NetMessage message in published)
                    {
                        var reader = new NetReader(message.Payload);
                        if (reader.U8() == 1) delivered.Add(reader.Text());
                    }
                }
                check("Vehicle repair scale: a slow frame limits serialization while a healthy vehicle still gets a turn",
                    peak == 8 && delivered.Count == 40, "peak=" + peak + " distinct=" + delivered.Count);
            }
            finally
            {
                frameTime.SetValue(null, previousFrame);
                Time.unscaledTime = hotOldTime; Time.unscaledDeltaTime = hotOldDelta;
                Set("Publish", null);
            }
            vehicles.Clear();
            var loaded = new Vehicle { Id = "loaded-repair" }; loaded.InitRepairWork(false); vehicles.Add(loaded); prepare();
            Call("ImportOwners", new Dictionary<string, string> { { loaded.Id, "p1" } });
            check("Vehicle repair: sidecar owners rebind an already restored native vehicle and repair to its colony purse", loaded.Payer == "p1" && loaded.RepairWork.Payer == "p1", "vehicle=" + loaded.Payer + " repair=" + loaded.RepairWork.Payer);
            var afterImport = new Vehicle { Id = loaded.Id }; vehicles.Clear(); vehicles.Add(afterImport); prepare();
            bool run = Convert.ToBoolean(Call("RepairPrefix", afterImport) ?? false); if (run) afterImport.InitRepairWork(false); Call("RepairPostfix", afterImport);
            check("Vehicle repair: native repair load after sidecar import binds the payer before creating and assigning workers", run && afterImport.Payer == "p1" && afterImport.RepairWork != null && afterImport.RepairWork.Payer == "p1", "ran=" + run + " payer=" + afterImport.Payer);
            if (afterImport.RepairWork != null)
            {
                Work cancelling = afterImport.RepairWork; cancelling.ThrowAfterDelete = true; int generation = Convert.ToInt32(Call("Generation", afterImport, cancelling));
                string error = Execute(2, afterImport.Id, generation);
                check("Vehicle repair: a presentation exception after native cancellation cannot falsely reject a committed cancel", error == null && afterImport.RepairWork == null && cancelling.Deleted == 1, error);
                error = Execute(1, afterImport.Id); string stale = Execute(2, afterImport.Id, generation);
                check("Vehicle repair: cancelled generations cannot act on a later repair of the same vehicle", error == null && stale != null && afterImport.RepairWork != null, "start=" + error + " stale=" + stale);
                Work destroying = afterImport.RepairWork; Call("DestroyingPrefix", afterImport); afterImport.DestroyVehicle();
                check("Vehicle repair: native destruction retires the host task and its worker roster", destroying.Deleted == 1 && afterImport.RepairWork == null, "retired=" + destroying.Deleted);
            }
            var taken = new Vehicle { Id = "take-vehicle" }; vehicles.Clear(); vehicles.Add(taken); prepare();
            int handle = NetHost.HandleOf(group); string take = Execute(3, taken.Id, groupHandle: handle);
            check("Vehicle repair: host take commands match native boarding without a patrol loop", take == null && group.OrdersHandlers.LastOrder is Gameplay.Units.Orders.TakeVehicleOrder && group.OrdersHandlers.Clear && !group.OrdersHandlers.CheckLoop, take);
            NetCoop.Enter("p0"); object previous = group.OrdersHandlers.LastOrder; take = Execute(3, taken.Id, groupHandle: handle);
            check("Vehicle repair: another seat cannot commandeer a squad when taking an unowned vehicle", take != null && ReferenceEquals(previous, group.OrdersHandlers.LastOrder), take); NetCoop.Enter("p1");
            var guestTarget = new Vehicle { Id = "guest-take-target" }; vehicles.Clear(); vehicles.Add(guestTarget); group.OrdersHandlers._group = group;
            Set("GuestMode", (Func<bool>)(() => true)); var guestOrder = new Gameplay.Units.Orders.TakeVehicleOrder(guestTarget); int beforeSent = Captured.Count;
            bool original = Convert.ToBoolean(Call("TakeOrderPrefix", group.OrdersHandlers, guestOrder, true, false));
            check("Vehicle repair: a guest native take click sends one intent without queuing locally", !original && Captured.Count == beforeSent + 1 && ReferenceEquals(previous, group.OrdersHandlers.LastOrder), "original=" + original + " sent=" + (Captured.Count - beforeSent));
            check("Vehicle repair: intercepted native take orders release constructor vehicle event subscriptions", guestTarget.OrderSubscriptions == 0, "subscriptions=" + guestTarget.OrderSubscriptions);
            Call("ImportOwners", new Dictionary<string, string> { { guestTarget.Id, "p2" } }); guestOrder = new Gameplay.Units.Orders.TakeVehicleOrder(guestTarget);
            original = Convert.ToBoolean(Call("TakeOrderPrefix", group.OrdersHandlers, guestOrder, true, false));
            check("Vehicle repair: refused native take orders also release their vehicle event subscriptions", !original && guestTarget.OrderSubscriptions == 0 && Captured.Count == beforeSent + 1, "subscriptions=" + guestTarget.OrderSubscriptions);
            Set("GuestMode", (Func<bool>)(() => false)); var failedClaim = new Vehicle { Id = "failed-unowned-repair", ThrowStart = true }; vehicles.Clear(); vehicles.Add(failedClaim); prepare();
            string failedStart = Execute(1, failedClaim.Id);
            check("Vehicle repair: a rejected native repair does not claim an unowned vehicle or change its payer", failedStart != null && Call("OwnerOf", failedClaim) == null && failedClaim.Payer == "p0", "error=" + failedStart + " owner=" + Call("OwnerOf", failedClaim) + " payer=" + failedClaim.Payer);
            var uiVehicle = new Vehicle { Id = "priority-ui-vehicle" }; uiVehicle.InitRepairWork(false); vehicles.Clear(); vehicles.Add(uiVehicle);
            Call("ImportOwners", new Dictionary<string, string> { { uiVehicle.Id, "p1" } }); int retainedGeneration = Convert.ToInt32(Call("Generation", uiVehicle, uiVehicle.RepairWork));
            var workPanel = new WorkPanel { _work = uiVehicle.RepairWork }; workPanel._gameKeysController.IsShifPressed = true;
            MethodInfo priorityButton = typeof(WorkPanel).GetMethod("OnPriorityPressed", BindingFlags.Instance | BindingFlags.NonPublic);
            Set("GuestMode", (Func<bool>)(() => true)); var notices = new List<string>(); Set("Say", (Action<string>)(message => notices.Add(message))); beforeSent = Captured.Count;
            bool handled = Convert.ToBoolean(Call("TryWorkUi", workPanel, priorityButton, new object[] { 2, true }));
            check("Vehicle repair: unsupported native shift priority is explained without silently becoming a single-work command", handled && Captured.Count == beforeSent && uiVehicle.RepairWork.Priority == 5 && notices.Count == 1, "handled=" + handled + " sent=" + (Captured.Count - beforeSent) + " priority=" + uiVehicle.RepairWork.Priority);
            workPanel._gameKeysController.IsShifPressed = false; beforeSent = Captured.Count;
            handled = Convert.ToBoolean(Call("TryWorkUi", workPanel, priorityButton, new object[] { 2, true }));
            check("Vehicle repair: ordinary priority clicks still use the acknowledged owner command path", handled && Captured.Count == beforeSent + 1 && uiVehicle.RepairWork.Priority == 5, "handled=" + handled + " sent=" + (Captured.Count - beforeSent));
            Set("GuestMode", (Func<bool>)(() => false)); Call("ResetTransport"); var assetOwners = new HashSet<string>(); Call("CollectRecoveryAssetOwners", assetOwners);
            check("Vehicle repair: disconnecting transport preserves repair identity and the seat's saved vehicle assets", Equals(Call("OwnerOf", uiVehicle), "p1") && Convert.ToInt32(Call("Generation", uiVehicle, uiVehicle.RepairWork)) == retainedGeneration && assetOwners.SetEquals(new[] { "p1" }) && Equals(Bridge.GetProperty("HasSaveState").GetValue(null), true), "owner=" + Call("OwnerOf", uiVehicle) + " generation=" + Call("Generation", uiVehicle, uiVehicle.RepairWork));
            FieldInfo dirty = typeof(NetCoop).GetField("_worldDirty", Static); object previousDirty = dirty.GetValue(null);
            try
            {
                var acquired = new Vehicle { Id = "acquired-owner", Owner = group }; dirty.SetValue(null, false); Call("OwnerPostfix", acquired);
                check("Vehicle repair: native vehicle acquisition marks changed stable ownership for sidecar persistence", Equals(Call("OwnerOf", acquired), "p1") && Equals(dirty.GetValue(null), true), "dirty=" + dirty.GetValue(null));
            }
            finally { dirty.SetValue(null, previousDirty); }

            Call("Reset"); Set("GuestMode", (Func<bool>)(() => true)); prepare();
            var ready = new Vehicle { Id = "pending-ready-17" };
            vehicles.Clear(); vehicles.Add(ready);
            IDictionary pending = (IDictionary)Bridge.GetField("Pending", Static).GetValue(null);
            for (int i = 0; i < 16; i++) pending.Add("pending-blocked-" + i, PendingVehicleState("pending-blocked-" + i, 999999));
            pending.Add(ready.Id, PendingVehicleState(ready.Id, 0));
            int loadsBefore = controller.Loads;
            for (int i = 0; i < 2; i++) { prepare(); Time.unscaledTime += .1f; Call("Tick"); }
            check("Vehicle repair: unavailable early pending vehicles cannot starve a later ready vehicle",
                !pending.Contains(ready.Id) && controller.Loads > loadsBefore,
                "pending=" + pending.Count + " loads=" + (controller.Loads - loadsBefore));

            Call("Reset"); Set("GuestMode", (Func<bool>)(() => true)); prepare();
            var failing = new Vehicle { Id = "pending-throws", ThrowStart = true };
            ready = new Vehicle { Id = "pending-ready-after-error" };
            vehicles.Clear(); vehicles.Add(failing); vehicles.Add(ready);
            pending = (IDictionary)Bridge.GetField("Pending", Static).GetValue(null);
            pending.Add(failing.Id, PendingVehicleState(failing.Id, 0, true));
            pending.Add(ready.Id, PendingVehicleState(ready.Id, 0));
            loadsBefore = controller.Loads; bool tickThrew = false;
            try { prepare(); Call("Tick"); }
            catch (TargetInvocationException) { tickThrew = true; }
            check("Vehicle repair: one failing pending vehicle cannot abort a later ready vehicle",
                !tickThrew && pending.Contains(failing.Id) && !pending.Contains(ready.Id) && controller.Loads > loadsBefore,
                "threw=" + tickThrew + " pending=" + pending.Count + " loads=" + (controller.Loads - loadsBefore));

            Call("Reset"); Set("GuestMode", (Func<bool>)(() => true)); prepare();
            failing = new Vehicle { Id = "receive-throws", ThrowStart = true };
            vehicles.Clear(); vehicles.Add(failing);
            object incoming = Call("Pack", PendingVehicleState(failing.Id, 0, true));
            bool receiveThrew = false;
            try { prepare(); Call("Receive", incoming); }
            catch (TargetInvocationException) { receiveThrew = true; }
            pending = (IDictionary)Bridge.GetField("Pending", Static).GetValue(null);
            check("Vehicle repair: a native failure while receiving state remains pending without throwing",
                !receiveThrew && pending.Contains(failing.Id),
                "threw=" + receiveThrew + " pending=" + pending.Count);
        }
        finally { people.Clear(); foreach (var pair in oldPeople) people[pair.Key] = pair.Value; bound.SetValue(null, oldBound); }
    }
    private static object PendingVehicleState(string key, int ownerHandle, bool failingWork = false)
    {
        Type state = Bridge.GetNestedType("State", BindingFlags.NonPublic);
        object value = Activator.CreateInstance(state, true);
        state.GetField("Key").SetValue(value, key);
        state.GetField("Owner").SetValue(value, "p1");
        state.GetField("OwnerHandle").SetValue(value, ownerHandle);
        state.GetField("VehicleJson").SetValue(value,
            "{\"Id\":\"" + key + "\",\"MapObject\":{\"Position\":{\"x\":2,\"y\":0,\"z\":3},"
            + "\"Rotation\":{\"x\":0,\"y\":0,\"z\":0},\"Scale\":{\"x\":1,\"y\":1,\"z\":1}},"
            + "\"Hp\":50,\"IsDiscovered\":false,\"IsWaiting\":false}");
        if (failingWork)
        {
            Type work = Bridge.GetNestedType("WorkState", BindingFlags.NonPublic);
            object pending = Activator.CreateInstance(work, true);
            work.GetField("Generation").SetValue(pending, 1);
            work.GetField("Resources").SetValue(pending, "[]");
            state.GetField("Work").SetValue(value, pending);
        }
        return value;
    }
    private static void Capture(object intent) { Captured.Add(intent); }
    private static Dictionary<object, object> Copy(IDictionary source) { var result = new Dictionary<object, object>(); foreach (DictionaryEntry entry in source) result[entry.Key] = entry.Value; return result; }
    private static void Restore(IDictionary destination, Dictionary<object, object> source) { destination.Clear(); foreach (var entry in source) destination[entry.Key] = entry.Value; }
}

namespace Gameplay.Units.Orders
{
    internal sealed class TakeVehicleOrder
    {
        public readonly object Vehicle;
        public TakeVehicleOrder(object vehicle)
        {
            Vehicle = vehicle;
            Subscribe("OnOwnerChanged", "HandleOwnerChanged"); Subscribe("OnDestroyed", "HandleVehicleDestruction");
        }
        private void Subscribe(string name, string callback)
        {
            EventInfo signal = Vehicle.GetType().GetEvent(name);
            signal.AddEventHandler(Vehicle, Delegate.CreateDelegate(signal.EventHandlerType, this, GetType().GetMethod(callback, BindingFlags.NonPublic | BindingFlags.Instance)));
        }
        private void HandleOwnerChanged(object group) { }
        private void HandleVehicleDestruction(UnityEngine.GameObject vehicle) { }
    }
}
