using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using TC = Controllers.Time.TimeController;
using Spawn = Gameplay.Units.Spawning.SwarmSpawner;
using MoveGroup = FunctionalMovementAuditRegressionTests.Group;
using MoveHandler = FunctionalMovementAuditRegressionTests.Handler;

/// <summary>
/// Regression tests for the 2027-01-02 audit findings: squad transfer/order, Shift-queued
/// local moves, per-owner work priorities, security call-off scope and wound counting.
/// </summary>
internal static class FunctionalAuditFixRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        SquadTransfer(check);
        QueuedMoveLifecycle(check);
        PopulationScopes(check);
        RaidAbsorption(check);
        WoundCounting(check);
    }

    // ---------------------------------------------------------------- squad membership

    public sealed class Member
    {
        public string Id { get; set; }
        public Squad Group;
        public object Health = new object();
        public bool IsInGroup;

        // Same shape as Character.AssignGroup: the old group is left through RemoveCharacter.
        public void AssignGroup(Squad group, bool silent, int indexToAssign = -1)
        {
            if (Group != null) Group.RemoveCharacter(this, silent);
            Group = group;
            if (group != null) { group.AddCharacter(this, indexToAssign); IsInGroup = true; }
            else IsInGroup = false;
        }
    }

    public sealed class Squad
    {
        public string Id { get; set; }
        public bool Retired;
        public Transform transform { get; } = new Transform();
        private readonly List<Member> _characters = new List<Member>();
        public IReadOnlyList<Member> Characters { get { return _characters; } }

        public void MoveTo(Vector3 position) { }

        public void AddCharacter(Member member, int atIndex)
        {
            if (atIndex < 0 || atIndex >= _characters.Count) _characters.Add(member);
            else _characters.Insert(atIndex, member);
        }

        public void RemoveCharacter(Member member, bool silent = false, bool ignoreEmpty = false)
        {
            int index = _characters.IndexOf(member);
            if (index < 0) return;
            _characters.RemoveAt(index);
            if (_characters.Count == 0 && !ignoreEmpty) SetGroupAsEmpty();
        }

        public void SwapTwoMembers(Member first, Member second)
        {
            int a = _characters.IndexOf(first), b = _characters.IndexOf(second);
            _characters[a] = second;
            _characters[b] = first;
        }

        private void SetGroupAsEmpty() { Retired = true; }
    }

    private static void SquadTransfer(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetGroups), typeof(NetUnits) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var peers = NetPeerRegistry.Snapshot();
        var index = (IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null);
        var added = new List<string>();
        var handles = new List<int> { 9101, 9102, 9103, 9104, 9105, 9106 };
        try
        {
            NetPeerRegistry.StartHost("host", "fix-transfer");
            typeof(NetGroups).GetField("_bound", Hidden).SetValue(null, true);
            typeof(NetGroups).GetField("_characters", Hidden).SetValue(null, typeof(Squad).GetProperty("Characters"));
            typeof(NetGroups).GetField("_moveTo", Hidden).SetValue(null, typeof(Squad).GetMethod("MoveTo"));
            typeof(NetGroups).GetField("_removeCharacter", Hidden).SetValue(null, typeof(Squad).GetMethod("RemoveCharacter"));
            typeof(NetGroups).GetField("_swapMembers", Hidden).SetValue(null, typeof(Squad).GetMethod("SwapTwoMembers"));
            typeof(NetGroups).GetField("_retireEmpty", Hidden).SetValue(null,
                typeof(Squad).GetMethod("SetGroupAsEmpty", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
            typeof(NetUnits).GetField("_bound", Hidden).SetValue(null, true);

            Func<Squad, string, Member> add = (squad, id) =>
            {
                var member = new Member { Id = id };
                index[id] = member;
                added.Add(id);
                member.AssignGroup(squad, true);
                return member;
            };

            Func<bool, bool> swap = reverse =>
            {
                NetGroups.Reset();
                var a = new Squad { Id = "fix-a" };
                var b = new Squad { Id = "fix-b" };
                add(a, "fix-x");
                add(b, "fix-y");
                NetGroups.Register(a.Id, a);
                NetGroups.Register(b.Id, b);
                var toA = new GroupState { Id = a.Id, Members = 1, Owner = "p0", Handle = 9101, CharacterIds = new[] { "fix-y" } };
                var toB = new GroupState { Id = b.Id, Members = 1, Owner = "p0", Handle = 9102, CharacterIds = new[] { "fix-x" } };
                var wire = NetCmd.DecGroups(NetCmd.EncGroups(reverse
                    ? new List<GroupState> { toB, toA } : new List<GroupState> { toA, toB }).Payload);
                NetGroups.Apply(wire);
                return !a.Retired && !b.Retired && a.Characters.Count == 1 && b.Characters.Count == 1
                    && a.Characters[0].Id == "fix-y" && b.Characters[0].Id == "fix-x"
                    && ReferenceEquals(a.Characters[0].Group, a) && ReferenceEquals(b.Characters[0].Group, b);
            };
            check("小队交换：两支单人小队互换成员不会让客机误判空队并销毁小队",
                swap(false) && swap(true), "两种到达顺序都必须保留两支小队");

            NetGroups.Reset();
            var c = new Squad { Id = "fix-c" };
            add(c, "fix-1"); add(c, "fix-2"); add(c, "fix-3");
            NetGroups.Register(c.Id, c);
            var order = new GroupState { Id = c.Id, Members = 3, Owner = "p0", Handle = 9103, CharacterIds = new[] { "fix-3", "fix-1", "fix-2" } };
            var ordered = NetCmd.DecGroups(NetCmd.EncGroups(new List<GroupState> { order }).Payload);
            NetGroups.Apply(ordered);
            NetGroups.Apply(ordered);
            check("小队成员顺序：房主换位后客机按权威顺序重排，重放保持一致",
                c.Characters[0].Id == "fix-3" && c.Characters[1].Id == "fix-1" && c.Characters[2].Id == "fix-2" && !c.Retired,
                "实际顺序 " + c.Characters[0].Id + "," + c.Characters[1].Id + "," + c.Characters[2].Id);

            NetGroups.Reset();
            var f = new Squad { Id = "fix-f" };
            add(f, "fix-p"); add(f, "fix-q"); add(f, "fix-r");
            NetGroups.Register(f.Id, f);
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = f.Id, Members = 3, Owner = "p0", Handle = 9104, CharacterIds = new[] { "fix-r", "fix-p" } } });
            check("小队成员顺序：迷雾隐藏的成员保留原位，可见成员按房主顺序排列",
                f.Characters.Count == 3 && f.Characters[0].Id == "fix-r" && f.Characters[1].Id == "fix-q" && f.Characters[2].Id == "fix-p",
                "实际顺序 " + f.Characters[0].Id + "," + f.Characters[1].Id + "," + f.Characters[2].Id);

            NetGroups.Reset();
            var d = new Squad { Id = "fix-d" };
            var e = new Squad { Id = "fix-e" };
            add(d, "fix-s"); add(e, "fix-t");
            NetGroups.Register(d.Id, d);
            NetGroups.Register(e.Id, e);
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = e.Id, Members = 2, Owner = "p0", Handle = 9106, CharacterIds = new[] { "fix-t", "fix-s" } } });
            bool moved = d.Characters.Count == 0 && !d.Retired && e.Characters.Count == 2 && e.Characters[1].Id == "fix-s";
            NetGroups.Apply(new List<GroupState> { new GroupState { Id = d.Id, Members = 0, Owner = "p0", Handle = 9105, CharacterIds = new string[0] } });
            check("小队转移：成员被调走后，房主报告空队时客机才退役该小队",
                moved && d.Retired && NetGroups.ByHostId(d.Id) == null && NetGroups.ByHostId(e.Id) != null,
                "调走时保留、房主确认空队后退役");
        }
        finally
        {
            foreach (string id in added) index.Remove(id);
            foreach (int handle in handles) NetCoop.ForgetSquad(handle);
            NetGroups.Reset();
            NetPeerRegistry.ApplyRoster(peers);
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
        }
    }

    // ---------------------------------------------------------------- queued local moves

    public sealed class ClickController
    {
        public readonly List<object> Selected = new List<object>();
    }

    private static void QueuedMoveLifecycle(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetGroups), typeof(NetOrders) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var link = new ConnectionJourneyRegressionTests.Link();
        var guest = new NetSession(NetRole.Client, "fix-move") { Diagnostic = true };
        float oldTime = Time.unscaledTime;
        try
        {
            NetGroups.Reset();
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            guest.JoinOn(link, 42);
            typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(guest, NetPhase.Active);
            typeof(NetSession).GetProperty("WorldSynchronized").SetValue(guest, true);
            Action<string, object> set = (name, value) => typeof(NetPatches).GetField(name, Hidden).SetValue(null, value);
            set("_session", guest); set("_hosting", false); set("_guestRecovery", false);
            set("_guestReadySent", true); set("_mySeat", "p1");
            typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { guest });
            typeof(NetGroups).GetField("_bound", Hidden).SetValue(null, true);
            typeof(NetGroups).GetField("_moveTo", Hidden).SetValue(null, typeof(MoveGroup).GetMethod("MoveTo"));
            typeof(NetGroups).GetField("_transform", Hidden).SetValue(null, typeof(UnityEngine.Component).GetProperty("transform"));
            typeof(NetGroups).GetField("_position", Hidden).SetValue(null, typeof(Transform).GetProperty("position"));
            typeof(NetOrders).GetField("_selectedSquads", Hidden).SetValue(null, typeof(ClickController).GetField("Selected"));
            typeof(NetOrders).GetField("_orderGroup", Hidden).SetValue(null,
                typeof(MoveHandler).GetField("_group", BindingFlags.NonPublic | BindingFlags.Instance));
            var group = new MoveGroup();
            var handler = group.OrdersHandlers;
            var controller = new ClickController();
            controller.Selected.Add(group);
            var state = new GroupState { Id = "fix-idle", Handle = 3121, Members = 2, Owner = "p1" };
            NetGroups.Register(state.Id, group);
            NetGroups.IndexHandle(state.Handle, state.Id, group);
            NetCoop.NoteSquadOwner(state.Handle, state.Owner);
            Action<float> follow = x =>
            {
                state.X = x;
                typeof(NetGroups).GetMethod("Follow", Hidden).Invoke(null, new object[] { state });
            };
            Func<float, bool, ushort> click = (x, queued) =>
            {
                var order = new Gameplay.Units.Orders.MoveOrder(new Vector3(x, 0, 0));
                handler._gameKeysController.IsShifPressed = queued;
                bool input = false;
                int count = link.Sent.Count;
                NetOrders.GroundMove submitted = null;
                if (NetOrders.MoveInputPrefix(controller, order.Target, ref input)
                    && NetOrders.GroundOrderPrefix(handler, order, true, true, true, ref submitted))
                    handler.GiveOrder(order, !queued);
                NetOrders.GroundOrderPostfix(handler, order, submitted);
                NetOrders.MoveInputFinalizer(null, input);
                if (link.Sent.Count != count + 1 || link.Sent[count].Type != NetMsg.Command)
                    throw new InvalidOperationException("native ground click did not submit exactly once");
                return new NetReader(link.Sent[count].Payload).U16();
            };
            Action<ushort, bool> ack = (id, ok) => guest.OnCmdResult(NetCmd.EncResult(id, ok, "move"));

            Time.unscaledTime = 10;
            follow(2);
            ushort first = click(20, false);
            handler.StartNext();
            ack(first, true);
            object active = NetGroups.CurrentLocalMove(state.Handle);
            ushort queued = click(80, true);
            ack(queued, true);
            bool waiting = active != null && ReferenceEquals(NetGroups.CurrentLocalMove(state.Handle), active)
                && handler.Orders.Count == 1 && handler.CurrentOrder != null;

            group.transform.position = new Vector3(20, 0, 0);
            Time.unscaledTime = 11;
            handler.CurrentOrder = null;
            handler.StartNext();
            group.ExecuteMove();
            follow(20);
            var promoted = NetGroups.CurrentLocalMove(state.Handle);
            check("移动队列：Shift 排队的命令开始执行后成为新的本地预测",
                waiting && promoted != null && !ReferenceEquals(promoted, active) && !promoted.Waiting && group.LastMove.x == 80,
                "排队期间不顶替当前预测，开始执行后接管");

            int sent = link.Sent.Count;
            NetOrders.SendIntent(new NetOrders.Intent { Kind = NetOrders.ReturnHome, Handle = state.Handle, Queued = false });
            ushort home = new NetReader(link.Sent[sent].Payload).U16();
            follow(10);
            ack(home, true);
            object orderAfterAck = handler.CurrentOrder;
            float afterAck = group.LastMove.x;
            group.ExecuteMove();
            check("移动队列：已接受的返家命令会撤回刚开始执行的排队移动",
                orderAfterAck == null && afterAck == 10 && group.LastMove.x == 10 && handler.Removed == 1,
                "撤回后位置=" + group.LastMove.x + " 剩余命令=" + (handler.CurrentOrder == null ? 0 : 1));

            Time.unscaledTime += 6;
            follow(10);
            group.ExecuteMove();
            check("移动队列：撤回后的排队移动不会再把小队拉回旧目的地",
                group.LastMove.x == 10 && handler.CurrentOrder == null && handler.Orders.Count == 0,
                "后续房主同步后位置=" + group.LastMove.x);
        }
        finally
        {
            NetPatches.RemoveAll();
            NetGroups.Reset();
            guest.Dispose();
            Time.unscaledTime = oldTime;
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
        }
    }

    // ---------------------------------------------------------------- per-owner work scopes

    public sealed class ScopeDraft { public int HousePriority { get; set; } }

    public sealed class ScopeHouse
    {
        private readonly string _id;
        public ScopeHouse(string id) { _id = id; }
        public string GetId() { return _id; }
        public Vector3 Position { get; set; }
        public ScopeDraft Draft { get; set; }
        public bool Free = true;
        public bool HasSpaceForCitizen() { return Free; }
    }

    public sealed class ScopeHousing { public object House { get; set; } }

    public sealed class ScopeRoom
    {
        public ScopeRoom Container { get { return this; } }
        public int SpaceLeftInCrates;
    }

    public sealed class ScopePerson
    {
        public string Id { get; set; }
        public bool IsTired;
        public bool Carrying;
        public float Quantity = 1f;
        public Vector3 Position { get; set; }
        public ScopeWork CurrentWork;
        public ScopeHousing HouseData { get; } = new ScopeHousing();
        public ScopePerson WorkModule { get { return this; } }
        public ScopePerson ResourceInHandModule { get { return this; } }
        public ScopePerson Resource { get { return this; } }
        public ScopePerson ResourceCrate { get { return this; } }
        public Action<ScopePerson> Released;
        public bool HaveResource() { return Carrying; }
        public void UnassignWork(bool areaWork)
        {
            if (CurrentWork == null) return;
            CurrentWork.Workers.Remove(this);
            CurrentWork = null;
            if (Released != null) Released(this);
        }
    }

    public sealed class ScopeWork
    {
        public ScopeHouse Home;
        public int Priority;
        public readonly List<ScopePerson> Workers = new List<ScopePerson>();
        public ScopeHouse GetRelatedStructure() { return Home; }
        public Vector3 GetPosition() { return Home == null ? new Vector3(1, 0, 0) : Home.Position; }
        public bool AddWorker(ScopePerson person)
        {
            bool result = false;
            if (!NetPopulation.AssignmentPrefix(this, person, ref result)) return result;
            Workers.Add(person);
            person.CurrentWork = this;
            return true;
        }
    }

    public sealed class ScopeGroup
    {
        public List<ScopeWork> _works = new List<ScopeWork>();
        public ScopeRoom _stockroomsController;
        public int WorksCount { get { return _works.Count; } }
        public int CurrentWorkers { get { int n = 0; foreach (ScopeWork work in _works) n += work.Workers.Count; return n; } }
        public int MaxWorkers { get { return _works.Count; } }
        public bool ValidateGroup(int expected) { return true; }
        public ScopeWork GetWorkForWorker()
        {
            foreach (ScopeWork work in _works) if (work.Workers.Count == 0) return work;
            return null;
        }
        public bool FindWork(ScopePerson person)
        {
            ScopeWork work = GetWorkForWorker();
            return work != null && work.AddWorker(person);
        }
        public bool TryGetClosestWorker(ScopeWork related, out ScopePerson candidate)
        {
            candidate = null;
            foreach (ScopeWork work in _works)
                foreach (ScopePerson person in work.Workers)
                    if (candidate == null) candidate = person;
            return candidate != null;
        }
        public void AlignWorkers() { throw new InvalidOperationException("unexpected worker alignment"); }
    }

    // Mirrors WorksPriorityManager: the manager's own stockrooms gate the crate check.
    public sealed class ScopeManager
    {
        public ScopeGroup[] _prioritiesWorks = { new ScopeGroup(), new ScopeGroup(), new ScopeGroup() };
        public ScopeRoom _stockroomsController;
        public Action ProcessPending;
        public ScopeManager(ScopeRoom room)
        {
            _stockroomsController = room;
            foreach (ScopeGroup group in _prioritiesWorks) group._stockroomsController = room;
        }
        public bool FindWork(ScopePerson worker)
        {
            for (int i = _prioritiesWorks.Length - 1; i > 0; i--)
                if (_prioritiesWorks[i].WorksCount > 0 && _prioritiesWorks[i].CurrentWorkers < _prioritiesWorks[i].MaxWorkers)
                    return _prioritiesWorks[i].FindWork(worker);
            return false;
        }
        public void RealignWorkers()
        {
            for (int i = _prioritiesWorks.Length - 1; i > 0; i--)
            {
                _prioritiesWorks[i].ValidateGroup(i);
                int missing = _prioritiesWorks[i].MaxWorkers - _prioritiesWorks[i].CurrentWorkers;
                for (int j = 0; j < missing; j++)
                {
                    ScopeWork work = _prioritiesWorks[i].GetWorkForWorker();
                    if (work == null) continue;
                    ScopePerson closest = ClosestWorker(work);
                    if (closest != null)
                    {
                        closest.UnassignWork(true);
                        if (ProcessPending != null) ProcessPending();
                    }
                    else if (_prioritiesWorks[i].CurrentWorkers > 0)
                    {
                        _prioritiesWorks[i].AlignWorkers();
                        return;
                    }
                }
            }
        }
        private ScopePerson ClosestWorker(ScopeWork work)
        {
            if (work.Priority == 0) return null;
            ScopePerson result = null;
            float best = float.MaxValue;
            for (int i = 0; i < work.Priority; i++)
            {
                ScopePerson candidate;
                if (_prioritiesWorks[i].CurrentWorkers == 0 || !_prioritiesWorks[i].TryGetClosestWorker(work, out candidate)) continue;
                Vector3 from = work.GetPosition(), to = candidate.Position;
                float d = (from.x - to.x) * (from.x - to.x) + (from.y - to.y) * (from.y - to.y) + (from.z - to.z) * (from.z - to.z);
                if (d < best && (!candidate.HaveResource()
                    || _stockroomsController.Container.SpaceLeftInCrates > candidate.ResourceCrate.Quantity))
                {
                    result = candidate;
                    best = d;
                }
            }
            return result;
        }
    }

    // Mirrors WorkController's worker bookkeeping around the patched entry points.
    public sealed class ScopeController
    {
        public ScopeManager _worksPriorityManager;
        public readonly HashSet<ScopePerson> _availableWorkers = new HashSet<ScopePerson>();
        public IReadOnlyCollection<ScopePerson> AvailableWorkers { get { return _availableWorkers; } }
        public readonly Queue<ScopePerson> _workersWaitingForWork = new Queue<ScopePerson>();
        public bool CanFindPriorityWork() { return true; }
        public bool CanBeAvailable(ScopePerson person) { return true; }
        public void AssignWorker(ScopeWork work) { NetPopulation.AssignWorkerPrefix(this, work); }
        public void ReplaceMissingWorker(ScopeWork work) { NetPopulation.ReplaceMissingWorkerPrefix(this, work); }
        public bool Find(ScopePerson person)
        {
            List<object[]> state;
            if (!NetPopulation.PriorityPrefix(_worksPriorityManager, new object[] { person }, out state)) return false;
            try { return _worksPriorityManager.FindWork(person); }
            finally { NetPopulation.PriorityFinalizer(null, state); }
        }
        public void Realign() { NetPopulation.RealignPrefix(_worksPriorityManager); }
        public void ProcessWorkersWaitingForWork()
        {
            int count = _workersWaitingForWork.Count;
            for (int i = 0; i < count; i++)
            {
                if (_workersWaitingForWork.Count <= 0) break;
                ScopePerson worker = _workersWaitingForWork.Dequeue();
                if (_availableWorkers.Contains(worker) && CanFindPriorityWork() && CanBeAvailable(worker)
                    && worker.CurrentWork == null) Find(worker);
            }
        }
    }

    public sealed class ScopeAssigner { public readonly List<ScopeHouse> Houses = new List<ScopeHouse>(); }

    public sealed class ScopeRequest
    {
        public ScopePerson _character;
        public ScopeAssigner _houseAssigner;
    }

    private static void PopulationScopes(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        var purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        object oldSeat = purses.Contains("p1") ? purses["p1"] : null;
        string oldPurseOwner = NetTreasury.CurrentOwner;
        var oldActive = NetPopulation.Active;
        var oldGuest = NetPopulation.GuestMode;
        var oldPopulation = NetPopulation.Export();
        object oldStock = typeof(GameBridge).GetField("_stockrooms", Hidden).GetValue(null);
        var hostRoom = new ScopeRoom();
        var guestRoom = new ScopeRoom();
        try
        {
            NetPeerRegistry.StartHost("host", "fix-scope");
            NetPopulation.Reset();
            NetPopulation.Active = () => true;
            NetPopulation.GuestMode = () => false;
            GameBridge.CaptureStockrooms(hostRoom);
            Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(seat, true);
            seatType.GetField("Controller").SetValue(seat, guestRoom);
            purses["p1"] = seat;
            if (!ReferenceEquals(guestRoom, NetEconomy.PurseFor("p1")) || !ReferenceEquals(hostRoom, NetEconomy.PurseFor("p0")))
                throw new InvalidOperationException("per-owner purses are not wired");

            var mine = new ScopeHouse("fix-mine") { Position = new Vector3(1, 0, 0) };
            var theirs = new ScopeHouse("fix-theirs") { Position = new Vector3(1, 0, 0) };
            if (!NetCoop.BindStructure(mine, "p1") || !NetCoop.BindStructure(theirs, "p0"))
                throw new InvalidOperationException("house ownership is not wired");

            Func<int, int, bool, int> realign = (hostSpace, guestSpace, carrying) =>
            {
                hostRoom.SpaceLeftInCrates = hostSpace;
                guestRoom.SpaceLeftInCrates = guestSpace;
                var manager = new ScopeManager(hostRoom);
                var controller = new ScopeController { _worksPriorityManager = manager };
                var low = new ScopeWork { Home = mine, Priority = 1 };
                var high = new ScopeWork { Home = mine, Priority = 2 };
                manager._prioritiesWorks[1]._works.Add(low);
                manager._prioritiesWorks[2]._works.Add(high);
                var worker = new ScopePerson { Id = "fix-worker", Carrying = carrying };
                NetPopulation.Bind(worker, "p1");
                worker.Released = person => { controller._availableWorkers.Add(person); controller._workersWaitingForWork.Enqueue(person); };
                low.AddWorker(worker);
                manager.ProcessPending = controller.ProcessWorkersWaitingForWork;
                controller.Realign();
                bool restored = ReferenceEquals(manager._stockroomsController, hostRoom)
                    && ReferenceEquals(manager._prioritiesWorks[1]._stockroomsController, hostRoom)
                    && ReferenceEquals(manager._prioritiesWorks[2]._stockroomsController, hostRoom)
                    && manager._prioritiesWorks[2]._works.Count == 1;
                return restored ? high.Workers.Count : -1;
            };
            check("独立居民：自动调工按该玩家自己的库房余量判断携带物资的工人能否调动",
                realign(0, 10, true) == 1 && realign(10, 0, true) == 0 && realign(10, 10, true) == 1 && realign(0, 0, true) == 0,
                "房主满、客人空时不能放行；房主空、客人满时必须放行");

            {
                hostRoom.SpaceLeftInCrates = 10;
                guestRoom.SpaceLeftInCrates = 10;
                var manager = new ScopeManager(hostRoom);
                var controller = new ScopeController { _worksPriorityManager = manager };
                var low = new ScopeWork { Home = mine, Priority = 1 };
                var high = new ScopeWork { Home = mine, Priority = 2 };
                var other = new ScopeWork { Home = theirs, Priority = 2 };
                manager._prioritiesWorks[1]._works.Add(low);
                manager._prioritiesWorks[2]._works.Add(high);
                manager._prioritiesWorks[2]._works.Add(other);
                var worker = new ScopePerson { Id = "fix-worker" };
                var outsider = new ScopePerson { Id = "fix-outsider" };
                NetPopulation.Bind(worker, "p1");
                NetPopulation.Bind(outsider, "p0");
                worker.Released = person => { controller._availableWorkers.Add(person); controller._workersWaitingForWork.Enqueue(person); };
                low.AddWorker(worker);
                controller._availableWorkers.Add(outsider);
                controller._workersWaitingForWork.Enqueue(outsider);
                manager.ProcessPending = controller.ProcessWorkersWaitingForWork;
                controller.Realign();
                check("独立居民：重新平衡不会吞掉其他基地排队等待派工的工人",
                    high.Workers.Count == 1 && ReferenceEquals(high.Workers[0], worker)
                        && other.Workers.Count == 1 && ReferenceEquals(other.Workers[0], outsider)
                        && controller._workersWaitingForWork.Count == 0
                        && manager._prioritiesWorks[2]._works.Count == 2
                        && ReferenceEquals(manager._prioritiesWorks[2]._stockroomsController, hostRoom),
                    "其他基地的工人必须在自己的任务范围内被派工");
            }

            {
                hostRoom.SpaceLeftInCrates = 10;
                guestRoom.SpaceLeftInCrates = 10;
                var manager = new ScopeManager(hostRoom);
                var controller = new ScopeController { _worksPriorityManager = manager };
                var low = new ScopeWork { Home = mine, Priority = 1 };
                var high = new ScopeWork { Home = mine, Priority = 2 };
                manager._prioritiesWorks[1]._works.Add(low);
                manager._prioritiesWorks[2]._works.Add(high);
                var worker = new ScopePerson { Id = "fix-worker" };
                var outsider = new ScopePerson { Id = "fix-outsider" };
                NetPopulation.Bind(worker, "p1");
                NetPopulation.Bind(outsider, "p0");
                worker.Released = person => { controller._availableWorkers.Add(person); controller._workersWaitingForWork.Enqueue(person); };
                low.AddWorker(worker);
                controller._availableWorkers.Add(outsider);
                manager.ProcessPending = controller.ProcessWorkersWaitingForWork;
                controller.ReplaceMissingWorker(high);
                check("独立居民：工人死亡后即使别的基地有闲人，本基地高优先级岗位也会补人",
                    high.Workers.Count == 1 && ReferenceEquals(high.Workers[0], worker) && low.Workers.Count == 0
                        && controller._availableWorkers.Contains(outsider),
                    "别人的闲人不能占位，也不能阻止本基地重新平衡");
            }

            {
                var controller = new ScopeController();
                var work = new ScopeWork { Home = mine };
                var rested = new ScopePerson { Id = "fix-rested", Position = new Vector3(20, 0, 0) };
                var tired = new ScopePerson { Id = "fix-tired", Position = new Vector3(1, 0, 0), IsTired = true };
                NetPopulation.Bind(rested, "p1");
                NetPopulation.Bind(tired, "p1");
                controller._availableWorkers.Add(rested);
                controller._availableWorkers.Add(tired);
                NetPopulation.AssignWorkerPrefix(controller, work);
                check("独立居民：派工沿用原生疲劳惩罚，优先选择已休息的工人",
                    work.Workers.Count == 1 && ReferenceEquals(work.Workers[0], rested),
                    "疲劳工人离岗位更近也不能优先");
            }

            {
                var near = new ScopeHouse("fix-near") { Position = new Vector3(1, 0, 0), Draft = new ScopeDraft { HousePriority = 1 } };
                var far = new ScopeHouse("fix-far") { Position = new Vector3(10, 0, 0), Draft = new ScopeDraft { HousePriority = 2 } };
                if (!NetCoop.BindStructure(near, "p1") || !NetCoop.BindStructure(far, "p1"))
                    throw new InvalidOperationException("house ownership is not wired");
                var person = new ScopePerson { Id = "fix-resident", Position = new Vector3(0, 0, 0) };
                NetPopulation.Bind(person, "p1");
                var assigner = new ScopeAssigner();
                assigner.Houses.Add(theirs);
                assigner.Houses.Add(near);
                assigner.Houses.Add(far);
                var request = new ScopeRequest { _character = person, _houseAssigner = assigner };
                NetPopulation.HouseRequestPrefix(request);
                bool better = ReferenceEquals(person.HouseData.House, far);
                far.Free = false;
                near.Draft.HousePriority = 2;
                person.HouseData.House = null;
                NetPopulation.HouseRequestPrefix(request);
                check("独立居民：分房沿用原生住宅等级优先，同等级才比较距离",
                    better && ReferenceEquals(person.HouseData.House, near),
                    "更近的一级住宅不能压过更远的二级住宅；满员和他人住宅都不参与");
            }
        }
        finally
        {
            NetPopulation.Import(oldPopulation);
            NetPopulation.Active = oldActive;
            NetPopulation.GuestMode = oldGuest;
            typeof(GameBridge).GetField("_stockrooms", Hidden).SetValue(null, oldStock);
            if (oldSeat == null) purses.Remove("p1"); else purses["p1"] = oldSeat;
            NetTreasury.Enter(oldPurseOwner);
            NetPeerRegistry.ApplyRoster(peers);
        }
    }

    // ---------------------------------------------------------------- security call-off

    private static void RaidAbsorption(Action<string, bool, string> check)
    {
        var cfg = new ModPackConfig
        {
            Enabled = true,
            Gameplay = new GameplaySection
            {
                Enabled = true, NightRaids = true, NightStartHour = 22, NightEndHour = 4,
                RaidChancePerHour = 0.12f, MinHoursBetweenRaids = 3,
                QuietEscalation = true, QuietHoursBeforeForcedRaid = 48
            },
            Security = new SecuritySection
            {
                Enabled = true, PerLairCleared = 0.18f, SecurityCap = 1f,
                RaidCallOffChance = 0.35f, RaidCallOffCost = 0.25f
            }
        };
        GameplayPatches.Apply(cfg);
        SecurityPatches.Apply(cfg);
        try
        {
            if (!GameplayPatches.Applied || !SecurityPatches.Applied)
                throw new InvalidOperationException("raid layers are not armed");
            TC.HourLengthInGts = 10; TC.IsPaused = false;
            UnityEngine.Random.Value = 0.1f;

            ThreatDirector.Arm(cfg.Gameplay);
            SecurityControl.Reset();
            SecurityControl.SeedFromCleared(6, cfg.Security);
            var spawner = new Spawn();
            TC.GameplayTime = 120; TC.Day = 1; TC.HourInt = 12;
            GameplayPatches.HourChangedPostfix(spawner);
            TC.GameplayTime = 600; TC.Day = 3; TC.HourInt = 12;
            RaidDecision forced = ThreatDirector.Evaluate(TC.GameplayTime, TC.HourInt, TC.HourLengthInGts, UnityEngine.Random.value);
            GameplayPatches.HourChangedPostfix(spawner);
            check("安保：白天强制袭击不能被安全度劝退",
                forced == RaidDecision.QuietEscalation && spawner.SpawnCount == 1 && SecurityControl.RaidsCalledOff == 0
                    && ThreatDirector.ForcedRaids == 1 && SecurityControl.Breaches == 1,
                "生成=" + spawner.SpawnCount + " 劝退=" + SecurityControl.RaidsCalledOff);

            ThreatDirector.Arm(cfg.Gameplay);
            SecurityControl.Reset();
            SecurityControl.SeedFromCleared(6, cfg.Security);
            spawner = new Spawn();
            TC.GameplayTime = 240; TC.Day = 2; TC.HourInt = 0;
            GameplayPatches.HourChangedPostfix(spawner);
            TC.GameplayTime = 710; TC.Day = 3; TC.HourInt = 23;
            RaidDecision night = ThreatDirector.Evaluate(TC.GameplayTime, TC.HourInt, TC.HourLengthInGts, UnityEngine.Random.value);
            GameplayPatches.HourChangedPostfix(spawner);
            check("安保：夜袭仍然可以被安全度劝退并扣除安全度",
                night == RaidDecision.NightRaid && spawner.SpawnCount == 0 && SecurityControl.RaidsCalledOff == 1
                    && Math.Abs(SecurityControl.Security - 0.75f) < 0.001f,
                "生成=" + spawner.SpawnCount + " 安全度=" + SecurityControl.Security.ToString("0.00"));
        }
        finally
        {
            GameplayPatches.RemoveAll();
            SecurityPatches.RemoveAll();
        }
    }

    // ---------------------------------------------------------------- wound counting

    public sealed class Wound { public float Hp { get; set; } = 100f; }

    public sealed class Gun
    {
        public bool IsExplosive;
        public object ResourceType = new object();
    }

    public sealed class Armor
    {
        public bool Blocks = true;
        public float Wear;
    }

    public sealed class WoundedSquad
    {
        public readonly List<Wounded> Members = new List<Wounded>();
        public bool Allow = true;
        public bool CanReceiveDamage(Gameplay.Units.GroupDamageType damageType, object weaponId) { return Allow; }
    }

    // The native ReceiveDamage order: group gate, protector, armour, then SubtractHp.
    public sealed class Wounded
    {
        public string Fraction = "Player";
        public Wound Health = new Wound();
        public Armor Gear = new Armor();
        public WoundedSquad Group;
        public WoundedSquad IGroup { get { return Group; } }
        public bool IsInGroup { get { return Group != null; } }

        public bool ReceiveDamage(Gun weapon, float dmg, object reason, object applier, Gameplay.Units.GroupDamageType damageType)
        {
            object[] state;
            SpecPatches.ReceiveDamagePrefix(this, ref dmg, weapon, new object[] { weapon, dmg, reason, applier, damageType }, out state);
            bool result = Native(weapon, dmg, reason, applier, damageType);
            SpecPatches.ReceiveDamageFinalizer(this, state);
            return result;
        }

        public bool Hit(Gun weapon, float damage)
        {
            return ReceiveDamage(weapon, damage, null, null, Gameplay.Units.GroupDamageType.ConventionalWeapon);
        }

        private bool Native(Gun weapon, float dmg, object reason, object applier, Gameplay.Units.GroupDamageType damageType)
        {
            if (IGroup != null && !IGroup.CanReceiveDamage(damageType, weapon == null ? null : weapon.ResourceType)) return false;
            Wounded protector;
            if (IsProtected(weapon, out protector) && protector.ReceiveDamage(weapon, dmg, reason, applier, damageType)) return true;
            if (weapon != null && CanProtectFrom(weapon)) { Protect(dmg); return false; }
            SubtractHp(dmg, reason, weapon);
            return true;
        }

        public bool IsProtected(Gun weapon, out Wounded protector)
        {
            protector = null;
            if (!IsInGroup) return false;
            if (Group.Members.Count >= 2 && ReferenceEquals(Group.Members[0], this) && (weapon == null || !weapon.IsExplosive))
            {
                protector = Group.Members[1];
                return true;
            }
            return false;
        }

        public bool CanProtectFrom(Gun weapon) { return weapon != null && Gear != null && Gear.Blocks; }
        public void Protect(float damage) { Gear.Wear += damage; }
        public void SubtractHp(float amount, object reason, Gun weapon)
        {
            SpecPatches.SubtractHpPrefix(this, ref amount);
            Health.Hp -= amount;
        }
    }

    private static void WoundCounting(Action<string, bool, string> check)
    {
        SpecPatches.Apply(new ModPackConfig());
        try
        {
            if (!SpecPatches.Applied) throw new InvalidOperationException("specialisation layer is not armed");
            typeof(SpecPatches).GetField("_subtractHooked", Hidden).SetValue(null, true);
            SpecControl.Reset();
            Func<Wounded, int> hits = person => { SpecState state = SpecControl.Get(person.Health); return state == null ? 0 : state.Hits; };
            Func<Wounded, int> role = person => SpecControl.RoleOf(person.Health);
            var gun = new Gun();

            var squad = new WoundedSquad();
            var soldier = new Wounded { Group = squad };
            squad.Members.Add(soldier);
            squad.Allow = false;
            soldier.Hit(gun, 10f);
            bool gate = hits(soldier) == 0 && soldier.Health.Hp == 100f && soldier.Gear.Wear == 0f;
            squad.Allow = true;
            for (int i = 0; i < 30; i++) soldier.Hit(gun, 10f);
            check("专精：护甲完全挡住的攻击不计受伤，也不磨损减免资格",
                gate && hits(soldier) == 0 && role(soldier) == (int)SpecRole.None
                    && soldier.Health.Hp == 100f && Math.Abs(soldier.Gear.Wear - 300f) < 0.001f,
                "命中=" + hits(soldier) + " 生命=" + soldier.Health.Hp);

            soldier.Gear = null;
            for (int i = 0; i < 29; i++) soldier.Hit(gun, 1f);
            bool before = hits(soldier) == 29 && role(soldier) == (int)SpecRole.None && Math.Abs(soldier.Health.Hp - 71f) < 0.001f;
            soldier.Hit(gun, 10f);
            bool promoted = hits(soldier) == 30 && role(soldier) == (int)SpecRole.Anchor && Math.Abs(soldier.Health.Hp - 61f) < 0.001f;
            soldier.Hit(gun, 10f);
            check("专精：第 30 次实际掉血才晋升坚守者，下一次受伤立即获得减伤",
                before && promoted && hits(soldier) == 31 && Math.Abs(soldier.Health.Hp - 52.8f) < 0.001f,
                "命中=" + hits(soldier) + " 生命=" + soldier.Health.Hp.ToString("0.0"));

            var pair = new WoundedSquad();
            var leader = new Wounded { Group = pair, Gear = null };
            var second = new Wounded { Group = pair, Gear = null };
            pair.Members.Add(leader);
            pair.Members.Add(second);
            var blast = new Gun { IsExplosive = true };
            for (int i = 0; i < 30; i++) leader.Hit(blast, 1f);
            leader.Hit(null, 10f);
            check("专精：队友替挡时只记实际受伤者，减免也不借用被保护者的专精",
                role(leader) == (int)SpecRole.Anchor && hits(leader) == 30 && Math.Abs(leader.Health.Hp - 70f) < 0.001f
                    && hits(second) == 1 && Math.Abs(second.Health.Hp - 90f) < 0.001f,
                "被保护者命中=" + hits(leader) + " 替挡者命中=" + hits(second) + " 替挡者生命=" + second.Health.Hp.ToString("0.0"));

            var shield = new WoundedSquad();
            var front = new Wounded { Group = shield };
            var back = new Wounded { Group = shield, Gear = null };
            shield.Members.Add(front);
            shield.Members.Add(back);
            for (int i = 0; i < 30; i++) back.Hit(null, 1f);
            front.Hit(null, 10f);
            check("专精：替挡者自己的坚守者减伤照常生效",
                hits(front) == 0 && front.Health.Hp == 100f && role(back) == (int)SpecRole.Anchor
                    && hits(back) == 31 && Math.Abs(back.Health.Hp - 61.8f) < 0.001f,
                "替挡者命中=" + hits(back) + " 替挡者生命=" + back.Health.Hp.ToString("0.0"));
        }
        finally
        {
            SpecPatches.RemoveAll();
        }
    }
}
