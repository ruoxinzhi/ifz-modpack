using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditCaptureWorkforceRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        foreach (string slot in new[] { "ProductionWork", "BuildWork", "RepairWork", "DefenseWork",
            "CarWorkshopWork", "CustomizationWork", "MendWork" }) Success(check, slot);
        Rejected(check, false, false);
        Rejected(check, true, false);
        Rejected(check, true, true);
        Aggregate(check);
        AggregateObserver(check, false);
        AggregateObserver(check, true);
        AggregateObserver(check, true, true);
        ReassignedParent(check);
        Headquarters(check);
        ObserverAndReentry(check);
        DestinationWorker(check);
        UnreleasedWorker(check, false);
        UnreleasedWorker(check, true);
    }

    private sealed class Draft
    {
        public bool Storage;
        public bool HasStorageModule { get { return Storage; } }
        public bool IsStockroom { get { return Storage; } }
        public bool IsPrivateStockroom { get { return false; } }
    }

    private sealed class Structure
    {
        public string Id = "capture-workforce";
        public Draft Draft { get; } = new Draft();
        public Controller Controller;
        public Work ProductionWork, BuildWork, RepairWork, DefenseWork, CarWorkshopWork,
            CustomizationWork, MendWork, CurrentWork;
        public AggregateWork ForesterWork;
        public string GetId() { return Id; }
    }

    private sealed class Controller
    {
        private readonly HashSet<object> _stockrooms = new HashSet<object>();
        public bool FailAdoption;
        public int Added, Removed;
        public void Add(object structure) { _stockrooms.Add(structure); }
        public bool Contains(object structure) { return _stockrooms.Contains(structure); }
        private void TryAddStockroom(object structure)
        {
            _stockrooms.Add(structure); Added++;
            if (FailAdoption) throw new InvalidOperationException("adoption rejected");
        }
        private void RemoveStockroom(object structure)
        {
            if (_stockrooms.Count == 1) return;
            if (_stockrooms.Remove(structure)) Removed++;
        }
    }

    private sealed class Person
    {
        public string Id { get; set; }
        public Module WorkModule { get; }
        public Person(string id) { Id = id; WorkModule = new Module(this); }
    }

    private sealed class Module
    {
        private readonly Person _person;
        public Work CurrentWork;
        public AggregateWork ParentWork;
        public bool NeededResource;
        public bool RejectUnassignment;
        public int Unassigned;
        public event Action<Person> OnWorkerUnassigned;
        public event Action<Person> OnWorkerUnassignedFromParentWork;
        public Module(Person person) { _person = person; }
        public object GetParentWork() { return ParentWork; }
        public void SetParentWork(AggregateWork parent)
        {
            bool hadParent = ParentWork != null;
            ParentWork = parent;
            if (hadParent && ParentWork == null) OnWorkerUnassignedFromParentWork?.Invoke(_person);
        }
        public void AssignWork(Work work)
        {
            UnassignWork(false); CurrentWork = work;
            work.Dispatcher.AssignWorker(_person); NeededResource = true;
        }
        public void UnassignWork(bool areaWork)
        {
            if (RejectUnassignment) throw new InvalidOperationException("native unassignment could not start");
            if (areaWork && ParentWork != null) ParentWork.RemoveCharacter(_person);
            if (CurrentWork == null) return;
            Work previous = CurrentWork; CurrentWork = null;
            previous.RemoveCharacter(_person);
            previous.Dispatcher.UnassignWorker(_person);
            NeededResource = false; Unassigned++;
            OnWorkerUnassigned?.Invoke(_person);
        }
    }

    private sealed class Dispatcher
    {
        private Controller _stockroomsController;
        private readonly HashSet<Person> _assigned = new HashSet<Person>();
        public Dispatcher(Controller purse) { _stockroomsController = purse; }
        public Controller Purse { get { return _stockroomsController; } }
        public bool Contains(Person p) { return _assigned.Contains(p); }
        public void AssignWorker(Person p) { _assigned.Add(p); }
        public void UnassignWorker(Person p) { _assigned.Remove(p); }
    }

    private class Work
    {
        protected readonly List<Person> _workers = new List<Person>();
        private Controller _stockroomsController;
        private readonly Dispatcher _resourcesDispatcher;
        public IReadOnlyList<Person> Workers { get { return _workers; } }
        public Dispatcher Dispatcher { get { return _resourcesDispatcher; } }
        public Controller Purse { get { return _stockroomsController; } }
        public event Action<Person> OnWorkerRemoved;
        public float Progress = .42f;
        public bool Done;
        public Work(Controller purse) { _stockroomsController = purse; _resourcesDispatcher = new Dispatcher(purse); }
        public virtual void Add(Person person)
        {
            _workers.Add(person); person.WorkModule.AssignWork(this);
        }
        public void RemoveCharacter(Person person)
        { int index = _workers.IndexOf(person); if (index >= 0) RemoveWorker(index); }
        protected virtual void RemoveWorker(int index)
        {
            Person person = _workers[index];
            _workers.RemoveAt(index);
            OnWorkerRemoved?.Invoke(person);
            person.WorkModule.UnassignWork(false);
        }
    }

    private sealed class AggregateWork : Work
    {
        private readonly List<Work> _works = new List<Work>();
        public IReadOnlyList<Work> Works { get { return _works; } }
        public Work UnemployedWork { get; }
        public int Reassignments;
        public AggregateWork(Controller purse) : base(purse) { UnemployedWork = new Work(purse); }
        public void AddChild(Work work) { _works.Add(work); }
        public void Assign(Person person, Work child)
        {
            _workers.Add(person); child.Add(person); person.WorkModule.SetParentWork(this);
            person.WorkModule.OnWorkerUnassigned += Reassign;
        }
        private void Reassign(Person person)
        { Reassignments++; UnemployedWork.Add(person); }
        protected override void RemoveWorker(int index)
        {
            Person person = _workers[index];
            person.WorkModule.OnWorkerUnassigned -= Reassign;
            base.RemoveWorker(index);
            person.WorkModule.SetParentWork(null);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<object, object> _previous = new Dictionary<object, object>();
        private readonly IDictionary _purses;
        private readonly Func<bool> _active, _guest;
        public readonly Controller Old = new Controller(), Next = new Controller();
        public readonly Structure Structure = new Structure();
        public Fixture(bool nativeDestination = true)
        {
            NetCoop.Reset(); NetBases.Reset(); NetPopulation.Reset(); NetPact.Reset(); NetPeerRegistry.Reset();
            NetPeerRegistry.Join("host"); NetPeerRegistry.Join("old"); NetPeerRegistry.Join("new"); NetPeerRegistry.Join("third");
            _active = NetPopulation.Active; _guest = NetPopulation.GuestMode;
            NetPopulation.Active = () => true; NetPopulation.GuestMode = () => false;
            _purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
            foreach (DictionaryEntry pair in _purses) _previous.Add(pair.Key, pair.Value);
            _purses.Clear();
            Set("_typesResolved", true); Set("_stockroomsType", typeof(Controller));
            Set("_tryAddStockroom", typeof(Controller).GetMethod("TryAddStockroom", Instance));
            Set("_removeStockroom", typeof(Controller).GetMethod("RemoveStockroom", Instance));
            Set("_stockrooms", typeof(Controller).GetField("_stockrooms", Instance));
            _purses["p1"] = Seat(Old, true); _purses["p2"] = Seat(Next, nativeDestination);
            _purses["p3"] = Seat(new Controller(), true);
            Structure.Controller = Old;
        }
        public Person Person(string id, string owner)
        { var p = new Person(id); NetPopulation.Bind(p, owner); return p; }
        public bool Register()
        { return NetCoop.RegisterControlledStructure(Structure.Id, "p1", 0f, 0f, Structure); }
        private void Set(string name, object value)
        { FieldInfo field = typeof(NetTreasury).GetField(name, Hidden); _fields.Add(field, field.GetValue(null)); field.SetValue(null, value); }
        private static object Seat(Controller controller, bool native)
        {
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(type, true);
            type.GetField("Native").SetValue(seat, native); type.GetField("Controller").SetValue(seat, controller);
            return seat;
        }
        public void Dispose()
        {
            foreach (var pair in _fields) pair.Key.SetValue(null, pair.Value);
            _purses.Clear(); foreach (var pair in _previous) _purses[pair.Key] = pair.Value;
            NetCoop.Reset(); NetBases.Reset(); NetPopulation.Reset(); NetPact.Reset(); NetPeerRegistry.Reset();
            NetPopulation.Active = _active; NetPopulation.GuestMode = _guest;
        }
    }

    private static void Success(Action<string, bool, string> check, string slot)
    {
        using (var f = new Fixture())
        {
            var work = new Work(f.Old); typeof(Structure).GetField(slot).SetValue(f.Structure, work);
            f.Structure.CurrentWork = work;
            Person person = f.Person("worker-" + slot, "p1"); work.Add(person); f.Register();
            int observed = 0;
            person.WorkModule.OnWorkerUnassigned += _ => {
                if (NetCoop.OwnerOfStructure(f.Structure) == "p2" && ReferenceEquals(work.Purse, f.Next)) observed++;
            };
            bool captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
            check("Capture workforce: " + slot + " releases the previous owner's native worker",
                captured && work.Workers.Count == 0 && person.WorkModule.CurrentWork == null
                    && person.WorkModule.Unassigned == 1 && !person.WorkModule.NeededResource
                    && !work.Dispatcher.Contains(person) && NetPopulation.OwnerOf(person) == "p1",
                "captured=" + captured + " remaining=" + work.Workers.Count + " unassigned=" + person.WorkModule.Unassigned);
            check("Capture workforce: " + slot + " preserves progress and commits owner before worker callbacks",
                captured && observed == 1 && work.Progress == .42f && !work.Done
                    && ReferenceEquals(work.Dispatcher.Purse, f.Next),
                "committedCallbacks=" + observed + " progress=" + work.Progress);
        }
    }

    private static void Rejected(Action<string, bool, string> check, bool stockroom, bool rejectAdoption)
    {
        using (var f = new Fixture(stockroom))
        {
            f.Structure.Draft.Storage = stockroom;
            var work = new Work(f.Old); f.Structure.ProductionWork = work;
            Person p = f.Person("rejected-worker", "p1"); work.Add(p); f.Register();
            if (stockroom) f.Old.Add(f.Structure);
            if (rejectAdoption) { f.Old.Add(new object()); f.Next.FailAdoption = true; }
            bool captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
            check("Capture workforce: " + (!stockroom ? "unavailable destination" : rejectAdoption ? "rejected adoption" : "the final stockroom") + " leaves workers untouched",
                !captured && NetCoop.OwnerOfStructure(f.Structure) == "p1" && work.Workers.Count == 1
                    && ReferenceEquals(p.WorkModule.CurrentWork, work) && p.WorkModule.Unassigned == 0
                    && ReferenceEquals(work.Purse, f.Old) && (!stockroom || f.Old.Contains(f.Structure))
                    && !f.Next.Contains(f.Structure),
                "captured=" + captured + " workers=" + work.Workers.Count + " unassigned=" + p.WorkModule.Unassigned);
        }
    }

    private static void Aggregate(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            var parent = new AggregateWork(f.Old); var active = new Work(f.Old);
            parent.AddChild(active); f.Structure.ForesterWork = parent; f.Structure.CurrentWork = parent;
            Person one = f.Person("aggregate-active", "p1"), two = f.Person("aggregate-idle", "p1");
            parent.Assign(one, active); parent.Assign(two, parent.UnemployedWork); f.Register();
            NetPeerRegistry.Leave("p1");
            bool captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
            check("Capture workforce: an offline colony's aggregate workers leave parent and both child states",
                captured && parent.Workers.Count == 0 && active.Workers.Count == 0 && parent.UnemployedWork.Workers.Count == 0
                    && one.WorkModule.ParentWork == null && two.WorkModule.ParentWork == null
                    && one.WorkModule.CurrentWork == null && two.WorkModule.CurrentWork == null
                    && parent.Reassignments == 0 && one.WorkModule.Unassigned == 1 && two.WorkModule.Unassigned == 1,
                "captured=" + captured + " parent=" + parent.Workers.Count + " child=" + active.Workers.Count + " idle=" + parent.UnemployedWork.Workers.Count);
            check("Capture workforce: aggregate children and dispatchers use the new purse after capture",
                captured && ReferenceEquals(parent.Purse, f.Next) && ReferenceEquals(active.Purse, f.Next)
                    && ReferenceEquals(active.Dispatcher.Purse, f.Next) && ReferenceEquals(parent.UnemployedWork.Purse, f.Next),
                "all surviving native work objects retain their state and change economic owner");
        }
    }

    private static void AggregateObserver(Action<string, bool, string> check, bool idle, bool throwParentObserver = false)
    {
        using (var f = new Fixture())
        {
            var parent = new AggregateWork(f.Old);
            var child = idle ? parent.UnemployedWork : new Work(f.Old);
            if (!idle) parent.AddChild(child);
            f.Structure.ForesterWork = parent; f.Structure.CurrentWork = parent;
            Person person = f.Person("aggregate-observer-" + idle, "p1");
            parent.Assign(person, child); f.Register();
            int parentNotifications = 0; bool cleanupObserved = false;
            person.WorkModule.OnWorkerUnassignedFromParentWork += _ => {
                parentNotifications++;
                cleanupObserved = person.WorkModule.CurrentWork == null && !child.Dispatcher.Contains(person)
                    && !person.WorkModule.NeededResource;
                if (throwParentObserver) throw new InvalidOperationException("parent cleanup observer failed after clearing pointer");
            };
            parent.OnWorkerRemoved += _ => { throw new InvalidOperationException("aggregate observer failed after roster removal"); };
            bool captured = false; Exception failure = null;
            try { captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2"); }
            catch (Exception e) { failure = e; }
            check("Capture workforce: a parent observer failure releases the " + (idle ? "idle" : "active") + " child and parent assignment"
                    + (throwParentObserver ? " even when the final notification throws" : ""),
                captured && failure == null && parent.Workers.Count == 0 && child.Workers.Count == 0
                    && person.WorkModule.CurrentWork == null && person.WorkModule.GetParentWork() == null
                    && !child.Dispatcher.Contains(person) && !person.WorkModule.NeededResource
                    && person.WorkModule.Unassigned == 1 && parentNotifications == 1 && cleanupObserved && parent.Reassignments == 0,
                "captured=" + captured + " parentRetained=" + (person.WorkModule.GetParentWork() != null)
                    + " currentRetained=" + (person.WorkModule.CurrentWork != null)
                    + " dispatcherRetained=" + child.Dispatcher.Contains(person) + " parentNotifications=" + parentNotifications
                    + " failure=" + failure?.Message);
        }
    }

    private static void ReassignedParent(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            var capturedParent = new AggregateWork(f.Old); var capturedChild = new Work(f.Old);
            capturedParent.AddChild(capturedChild); f.Structure.ForesterWork = capturedParent;
            var nextParent = new AggregateWork(f.Old); var nextChild = new Work(f.Old); nextParent.AddChild(nextChild);
            Person person = f.Person("reassigned-during-capture", "p1"); capturedParent.Assign(person, capturedChild); f.Register();
            capturedParent.OnWorkerRemoved += _ => { throw new InvalidOperationException("aggregate observer failed after roster removal"); };
            person.WorkModule.OnWorkerUnassigned += p => nextParent.Assign(p, nextChild);
            bool captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
            check("Capture workforce: cleanup preserves an unrelated parent assigned during native notifications",
                captured && capturedParent.Workers.Count == 0 && capturedChild.Workers.Count == 0
                    && !capturedChild.Dispatcher.Contains(person)
                    && ReferenceEquals(person.WorkModule.GetParentWork(), nextParent)
                    && ReferenceEquals(person.WorkModule.CurrentWork, nextChild)
                    && nextParent.Workers.Count == 1 && nextChild.Workers.Count == 1 && nextChild.Dispatcher.Contains(person),
                "captured=" + captured + " unrelatedParentRetained=" + ReferenceEquals(person.WorkModule.GetParentWork(), nextParent));
        }
    }

    private static void Headquarters(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            f.Structure.Draft.Storage = true; f.Old.Add(f.Structure); f.Old.Add(new object());
            var work = new Work(f.Old); f.Structure.RepairWork = work;
            Person p = f.Person("hq-repair-worker", "p1"); work.Add(p);
            NetBases.Register(f.Structure.Id, "p1", 0f, 0f, f.Structure);
            int observed = 0; p.WorkModule.OnWorkerUnassigned += _ => { if (NetBases.Find(f.Structure.Id).Owner == "p2") observed++; };
            bool captured = NetBases.Capture(f.Structure.Id, "p2");
            check("Capture workforce: headquarters and ordinary buildings use the same native labor handover",
                captured && work.Workers.Count == 0 && p.WorkModule.CurrentWork == null && observed == 1
                    && !f.Old.Contains(f.Structure) && f.Next.Contains(f.Structure),
                "captured=" + captured + " workers=" + work.Workers.Count + " committedCallbacks=" + observed);
        }
    }

    private static void ObserverAndReentry(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            var work = new Work(f.Old); f.Structure.ProductionWork = work;
            Person one = f.Person("callback-one", "p1"), two = f.Person("callback-two", "p1");
            work.Add(one); work.Add(two); f.Register();
            bool nestedAccepted = false; int callbacks = 0;
            work.OnWorkerRemoved += p => {
                callbacks++; nestedAccepted |= NetCoop.TransferControlledStructure(f.Structure.Id, "p3");
                if (callbacks == 1) throw new InvalidOperationException("observer failed after native removal");
            };
            bool captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
            check("Capture workforce: notification reentry cannot steal an in-flight ownership handover",
                captured && !nestedAccepted && NetCoop.OwnerOfStructure(f.Structure) == "p2",
                "captured=" + captured + " nestedAccepted=" + nestedAccepted + " owner=" + NetCoop.OwnerOfStructure(f.Structure));
            check("Capture workforce: an observer exception cannot leave a worker serving the captured building",
                captured && work.Workers.Count == 0 && one.WorkModule.CurrentWork == null && two.WorkModule.CurrentWork == null
                    && !work.Dispatcher.Contains(one) && !work.Dispatcher.Contains(two)
                    && one.WorkModule.Unassigned == 1 && two.WorkModule.Unassigned == 1,
                "remaining=" + work.Workers.Count + " callbacks=" + callbacks + " unassigned=" + one.WorkModule.Unassigned + "/" + two.WorkModule.Unassigned);
        }
    }

    private static void UnreleasedWorker(Action<string, bool, string> check, bool headquarters)
    {
        using (var f = new Fixture())
        {
            var work = new Work(f.Old); f.Structure.ProductionWork = work;
            Person person = f.Person("native-cleanup-failure-" + headquarters, "p1"); work.Add(person);
            person.WorkModule.RejectUnassignment = true;
            if (headquarters)
            {
                f.Structure.Draft.Storage = true; f.Old.Add(f.Structure); f.Old.Add(new object());
                NetBases.Register(f.Structure.Id, "p1", 0f, 0f, f.Structure);
            }
            else f.Register();
            bool returned = false, captured = false; Exception failure = null;
            try
            {
                captured = headquarters ? NetBases.Capture(f.Structure.Id, "p2")
                    : NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
                returned = true;
            }
            catch (Exception e) { failure = e; }
            string owner = headquarters ? NetBases.Find(f.Structure.Id).Owner : NetCoop.OwnerOfStructure(f.Structure);
            check("Capture workforce: " + (headquarters ? "headquarters" : "ordinary structure")
                    + " reports a committed native cleanup failure instead of a refused transfer",
                !returned && failure is InvalidOperationException && owner == "p2"
                    && ReferenceEquals(work.Purse, f.Next) && ReferenceEquals(person.WorkModule.CurrentWork, work)
                    && (!headquarters || !f.Old.Contains(f.Structure) && f.Next.Contains(f.Structure)),
                "returned=" + returned + " captured=" + captured + " owner=" + owner + " failure=" + failure?.Message);
        }
    }

    private static void DestinationWorker(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            NetPact.TryOfferAlliance("p1", "p2"); NetPact.TryAcceptAlliance("p2", "p1");
            var work = new Work(f.Old); f.Structure.ProductionWork = work;
            Person old = f.Person("allied-old", "p1"), next = f.Person("destination-existing", "p2");
            work.Add(old); work.Add(next); f.Register();
            bool captured = NetCoop.TransferControlledStructure(f.Structure.Id, "p2");
            check("Capture workforce: an alliance does not grant the former owner's labor to the new owner",
                captured && old.WorkModule.CurrentWork == null && old.WorkModule.Unassigned == 1 && NetPopulation.OwnerOf(old) == "p1",
                "allied labor remains its original player's asset");
            check("Capture workforce: workers already belonging to the destination stay assigned",
                captured && work.Workers.Count == 1 && ReferenceEquals(work.Workers[0], next)
                    && ReferenceEquals(next.WorkModule.CurrentWork, work) && next.WorkModule.Unassigned == 0,
                "destinationWorkers=" + work.Workers.Count + " unassigned=" + next.WorkModule.Unassigned);
        }
    }
}
