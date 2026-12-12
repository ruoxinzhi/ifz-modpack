using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditWorkOrdersRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Methods = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static Type Bridge { get { return typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetWorkOrders"); } }
    private static readonly List<object> Sent = new List<object>();
    private static void Capture(object intent) { Sent.Add(intent); }
    private sealed class Resident
    {
        private string _id;
        public string Id { get { ResidentIdReads++; return _id; } set { _id = value; } }
        public Vector3 Position { get; set; }
        public bool IsTired { get; set; }
    }
    private sealed class Draft { public string Id = "test-tower"; }
    private sealed class Structure
    {
        public string Id;
        public Draft Draft { get; } = new Draft();
        public Vector3 Position { get; set; }
        public Work DefenseWork;
        public bool IsClaimedByPlayer { get { return true; } }
        public bool IsDone { get { return true; } }
        public bool IsDemolishedOrRubble { get; set; }
        public string GetId() { return Id; }
    }
    private sealed class Work
    {
        private readonly Structure _structure;
        private readonly List<Resident> _workers = new List<Resident>();
        private int _maxWorkers = 4, _initialMaxWorkers = 4, _priority = 5;
        public IReadOnlyList<Resident> Workers { get { return _workers; } }
        public int MaxWorkers
        {
            get { return _maxWorkers; }
            set { _maxWorkers = value; while (_workers.Count > value) RemoveWorker(); }
        }
        public int InitialMaxWorkers { get { return _initialMaxWorkers; } }
        public int Priority { get { return _priority; } set { _priority = value; } }
        public bool IsDone { get { return false; } }
        public Work(Structure structure) { _structure = structure; }
        public object GetRelatedStructure() { return _structure; }
        public Vector3 GetPosition() { return _structure.Position; }
        public bool AddWorker(Resident resident)
        {
            bool result = false;
            if (!NetPopulation.AssignmentPrefix(this, resident, ref result)) return result;
            if (_workers.Count >= MaxWorkers || _workers.Contains(resident)) return false;
            _workers.Add(resident); Controller.Available.Remove(resident); return true;
        }
        public void RemoveWorker()
        {
            if (_workers.Count == 0) return;
            Resident person = _workers[0]; _workers.RemoveAt(0); Controller.Available.Add(person);
        }
        public void RemoveAllWorkers() { while (_workers.Count > 0) RemoveWorker(); }
        public int GetTiredWorkersCount() { int n = 0; foreach (Resident p in _workers) if (p.IsTired) n++; return n; }
    }
    private readonly struct AssignSignal
    {
        public readonly Work WorkBase; public readonly int Amount; public readonly bool SetPriority;
        public AssignSignal(Work workBase, int amount, bool setPriority = true)
        { WorkBase = workBase; Amount = amount; SetPriority = setPriority; }
    }
    private readonly struct PrioritySignal
    {
        public readonly Work WorkBase; public readonly int NewPriority; public readonly bool AllBuildings;
        public PrioritySignal(Work workBase, int newPriority, bool allBuildings)
        { WorkBase = workBase; NewPriority = newPriority; AllBuildings = allBuildings; }
    }
    private sealed class NativeController
    {
        private List<Work> _works = new List<Work>();
        public readonly List<Resident> Available = new List<Resident>();
        public IEnumerable AvailableWorkers { get { return Available; } }
        public int AssignCalls, PriorityCalls;
        public bool ThrowPriority;
        public void Add(Work work) { _works.Add(work); }
        private void AssignWorkers(AssignSignal signal)
        {
            AssignCalls++;
            for (int i = 0; i < signal.Amount; i++) NetPopulation.AssignWorkerPrefix(this, signal.WorkBase);
        }
        private void OnPriorityChange(PrioritySignal signal)
        {
            PriorityCalls++;
            if (ThrowPriority) throw new InvalidOperationException("native priority fixture refusal");
            if (!signal.AllBuildings) { signal.WorkBase.Priority = signal.NewPriority; return; }
            foreach (Work work in _works)
                if (((Structure)work.GetRelatedStructure()).Draft.Id == ((Structure)signal.WorkBase.GetRelatedStructure()).Draft.Id)
                    work.Priority = signal.NewPriority;
        }
        public bool Contains(Work work) { return _works.Contains(work); }
    }
    private static NativeController Controller;
    private static int ResidentIdReads;
    private sealed class Keys { public bool IsShifPressed { get; set; } }
    private sealed class Panel
    {
        public Work _work; public Keys _gameKeysController = new Keys(); public int LocalEdits, Refreshes;
        public bool _isAlarm;
        public void Add() { LocalEdits++; }
        public void Remove() { LocalEdits++; _work.RemoveWorker(); }
        public void AddMaxWorkers() { LocalEdits++; }
        public void RemoveAllWorkers() { LocalEdits++; _work.RemoveAllWorkers(); }
        public void IncreaseMaxWorkers() { LocalEdits++; _work.MaxWorkers++; }
        public void DecreaseMaxWorkers() { LocalEdits++; _work.MaxWorkers--; }
        public void OnPriorityPressed(int priority, bool leftButton) { LocalEdits++; _work.Priority = priority; }
        public void SetWork(Work work) { _work = work; }
        private void UpdateWorkersCounter() { Refreshes++; }
    }
    private static object Call(string method, params object[] args)
    { MethodInfo m = Bridge == null ? null : Bridge.GetMethod(method, Methods); return m == null ? null : m.Invoke(null, args); }
    private static void Set(string field, object value)
    { FieldInfo f = Bridge == null ? null : Bridge.GetField(field, BindingFlags.Static | BindingFlags.Public); if (f != null) f.SetValue(null, value); }
    private static int Generation(Structure structure)
    {
        IList states = Call("Describe", structure) as IList;
        return states == null || states.Count == 0 ? 1 : Convert.ToInt32(GameBridge.Member(states[0], "Generation"));
    }
    private static NetMessage Order(Structure s, int generation, byte kind, int amount = 1, bool all = false)
    {
        // A cold selector can load framework assemblies after the first command,
        // invalidating the type alias that stands in for the native controller.
        // Rebind that external fixture; the production resolver remains unchanged.
        typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
        ((IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null))["Gameplay.Units.Workers.WorkSystem.WorkController"] = typeof(NativeController);
        ((IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null))[typeof(NativeController)] = Controller;
        ((IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null))[typeof(NativeController)] = Time.unscaledTime;
        return new NetMessage(NetMsg.Command, new NetWriter().U16(43001).U8(26).Text(s.Id).Text("DefenseWork").I32(generation).U8(kind).I32(amount).Bool(all).Build());
    }
    private static bool Accepted(NetMessage result)
    { var reader = new NetReader(result.Payload); reader.U16(); return reader.Bool(); }
    private static string Reason(NetMessage result)
    { var reader = new NetReader(result.Payload); reader.U16(); reader.Bool(); return reader.Text(); }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type t in new[] { typeof(NetStructureOrders), typeof(NetPopulation), typeof(NetUnits) })
            foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                if (!f.IsLiteral && !f.IsInitOnly) saved[f] = f.GetValue(null);
        if (Bridge != null) foreach (FieldInfo f in Bridge.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            if (!f.IsLiteral && !f.IsInitOnly) saved[f] = f.GetValue(null);
        var oldStructures = NetCoop.ExportStructureOwners(); var oldPopulation = NetPopulation.Export();
        string owner = NetCoop.CurrentOwner;
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        IDictionary instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        IDictionary peopleIndex = (IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null);
        var oldTypes = Snapshot(types); var oldInstances = Snapshot(instances); var oldTimes = Snapshot(times);
        var oldPeopleIndex = Snapshot(peopleIndex);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden); object oldCount = assemblyCount.GetValue(null);
        try
        {
            Call("Reset"); NetStructureOrders.Reset(); NetPopulation.Reset(); Sent.Clear(); peopleIndex.Clear();
            typeof(NetUnits).GetField("_bound", Hidden).SetValue(null, true);
            NetPopulation.Active = () => true; NetPopulation.GuestMode = () => false;
            NetStructureOrders.Active = () => true; NetStructureOrders.GuestMode = () => false;
            Set("Active", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => false));
            Set("CanSend", (Func<bool>)(() => true)); Set("MySeat", (Func<string>)(() => "p1"));
            var a = new Structure { Id = "labor-own-a", Position = new Vector3(20f, 0f, 20f) }; a.DefenseWork = new Work(a);
            var b = new Structure { Id = "labor-own-b", Position = new Vector3(50f, 0f, 50f) }; b.DefenseWork = new Work(b);
            var other = new Structure { Id = "labor-other" }; other.DefenseWork = new Work(other);
            NetCoop.BindStructure(a, "p1"); NetCoop.BindStructure(b, "p1"); NetCoop.BindStructure(other, "p0");
            NetStructureOrders.Snapshot = () => new List<object> { a, b, other };
            Controller = new NativeController(); Controller.Add(a.DefenseWork); Controller.Add(b.DefenseWork); Controller.Add(other.DefenseWork);
            types["Gameplay.Units.Workers.WorkSystem.WorkController"] = typeof(NativeController);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            instances[typeof(NativeController)] = Controller; times[typeof(NativeController)] = Time.unscaledTime;
            for (int i = 0; i < 12; i++)
            {
                var person = new Resident { Id = "labor-person-" + i, Position = a.Position, IsTired = i == 0 };
                Controller.Available.Add(person); NetPopulation.Bind(person, i == 0 ? "p0" : "p1");
                peopleIndex[person.Id] = person;
            }
            NetCoop.Enter("p1"); int generation = Generation(a);
            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", Hidden);
            object previousSaveConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                string refusal = NetWorkOrders.Execute(new NetWorkOrders.Intent
                { Key = a.Id, Slot = "DefenseWork", Generation = generation, Kind = NetWorkOrders.Decrease, Amount = 1 });
                check("Native labor: direct host workforce changes are refused during an in-flight save",
                    GameplayPersistence.NativeSaveInProgress && refusal != null && a.DefenseWork.MaxWorkers == 4,
                    "refusal=" + refusal + " maximum=" + a.DefenseWork.MaxWorkers);
                var savePanel = new Panel { _work = a.DefenseWork };
                bool runNative = (bool)Call("UiPrefix", savePanel, typeof(Panel).GetMethod("DecreaseMaxWorkers"), new object[0]);
                if (runNative) savePanel.DecreaseMaxWorkers();
                check("Native labor UI: host workforce buttons preserve native work while a save is in flight",
                    !runNative && savePanel.LocalEdits == 0 && a.DefenseWork.MaxWorkers == 4,
                    "runNative=" + runNative + " maximum=" + a.DefenseWork.MaxWorkers);
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, previousSaveConfig);
                a.DefenseWork.MaxWorkers = 4;
            }
            a.IsDemolishedOrRubble = true;
            string rubbleRefusal = NetWorkOrders.Execute(new NetWorkOrders.Intent
            { Key = a.Id, Slot = "DefenseWork", Generation = generation, Kind = NetWorkOrders.Decrease, Amount = 1 });
            check("Current game labor: a living rubble building cannot change its workforce",
                rubbleRefusal != null && a.DefenseWork.MaxWorkers == 4,
                "refusal=" + rubbleRefusal + " maximum=" + a.DefenseWork.MaxWorkers);
            a.IsDemolishedOrRubble = false;
            a.DefenseWork.MaxWorkers = 4;
            NetMessage result = NetCmd.Execute(Order(a, generation, 1, 10), new NetCmd.Env());
            bool mineOnly = a.DefenseWork.Workers.Count == 4;
            foreach (Resident person in a.DefenseWork.Workers) mineOnly &= person.Id != "labor-person-0";
            check("Native labor: Shift-add reaches native assignment and draws only the requesting colony's workers",
                Accepted(result) && Controller.AssignCalls == 1 && mineOnly, "assigned=" + a.DefenseWork.Workers.Count + " reason=" + Reason(result));
            result = NetCmd.Execute(Order(a, generation, 2, 10), new NetCmd.Env());
            check("Native labor: Shift-remove releases the assigned workers on the host",
                Accepted(result) && a.DefenseWork.Workers.Count == 0, Reason(result));
            result = NetCmd.Execute(Order(a, generation, 3), new NetCmd.Env());
            check("Native labor: fill-all uses the native target capacity",
                Accepted(result) && a.DefenseWork.Workers.Count == 4, Reason(result));
            result = NetCmd.Execute(Order(a, generation, 4), new NetCmd.Env());
            check("Native labor: remove-all releases the native host roster",
                Accepted(result) && a.DefenseWork.Workers.Count == 0, Reason(result));
            result = NetCmd.Execute(Order(a, generation, 6, 10), new NetCmd.Env());
            bool lowered = Accepted(result) && a.DefenseWork.MaxWorkers == 0;
            result = NetCmd.Execute(Order(a, generation, 5, 10), new NetCmd.Env());
            check("Native labor: target capacity clamps at zero and the native initial capacity",
                lowered && Accepted(result) && a.DefenseWork.MaxWorkers == 4, Reason(result));
            result = NetCmd.Execute(Order(a, generation, 7, 2, true), new NetCmd.Env());
            check("Native labor: batch priority changes both owned buildings and leaves the other colony untouched",
                Accepted(result) && a.DefenseWork.Priority == 2 && b.DefenseWork.Priority == 2 && other.DefenseWork.Priority == 5, Reason(result));
            result = NetCmd.Execute(Order(other, Generation(other), 6, 10), new NetCmd.Env());
            check("Native labor: the host rejects a forged request against another colony",
                !Accepted(result) && other.DefenseWork.MaxWorkers == 4 && Reason(result).Contains("不属于"), Reason(result));
            int callsBeforeInvalid = Controller.AssignCalls;
            result = NetCmd.Execute(Order(a, generation, 1, int.MaxValue), new NetCmd.Env());
            check("Native labor: malformed worker amounts never reach the native assignment loop",
                !Accepted(result) && a.DefenseWork.Workers.Count == 0 && Controller.AssignCalls == callsBeforeInvalid
                    && Reason(result).Contains("无效"), Reason(result));
            NativePriorityIsolation(check, a, b, other);
            Controller.ThrowPriority = true;
            result = NetCmd.Execute(Order(a, generation, 7, 3, true), new NetCmd.Env()); Controller.ThrowPriority = false;
            check("Native labor: a native priority exception restores every colony's work registry",
                !Accepted(result) && Controller.Contains(a.DefenseWork) && Controller.Contains(b.DefenseWork)
                    && Controller.Contains(other.DefenseWork) && other.DefenseWork.Priority == 5
                    && Reason(result).Contains("native priority fixture refusal"), Reason(result));

            GuestUi(check, a);
            Set("GuestMode", (Func<bool>)(() => false)); NetPopulation.GuestMode = () => false;
            result = NetCmd.Execute(Order(a, generation, 3), new NetCmd.Env());
            var states = NetStructureOrders.Baseline();
            a.DefenseWork.RemoveAllWorkers(); a.DefenseWork.MaxWorkers = 1; a.DefenseWork.Priority = 5;
            Set("GuestMode", (Func<bool>)(() => true)); NetPopulation.GuestMode = () => true; NetStructureOrders.GuestMode = () => true;
            foreach (NetMessage message in states) NetStructureOrders.Receive(message);
            NetStructureOrders.ApplyPending();
            check("Native labor: the authoritative structure stream restores worker count, target capacity and priority",
                a.DefenseWork.Workers.Count == 4 && a.DefenseWork.MaxWorkers == 4 && a.DefenseWork.Priority == 2,
                "workers=" + a.DefenseWork.Workers.Count + " max=" + a.DefenseWork.MaxWorkers + " priority=" + a.DefenseWork.Priority);
            a.DefenseWork.Priority = 4;
            bool malformed = false;
            try
            {
                byte[] truncated = new byte[states[0].Payload.Length-1]; Array.Copy(states[0].Payload, truncated, truncated.Length);
                NetStructureOrders.Receive(new NetMessage(NetMsg.StructureState, truncated));
            }
            catch (Exception) { malformed = true; }
            NetStructureOrders.ApplyPending();
            check("Native labor: a truncated workforce batch cannot commit the already-parsed first structure",
                malformed && a.DefenseWork.Priority == 4 && a.DefenseWork.Workers.Count == 4,
                "malformed=" + malformed + " priority=" + a.DefenseWork.Priority);
            a.DefenseWork.Priority = 2;
            Set("GuestMode", (Func<bool>)(() => false)); NetPopulation.GuestMode = () => false; NetStructureOrders.GuestMode = () => false;
            a.DefenseWork = new Work(a); Generation(a);
            result = NetCmd.Execute(Order(a, generation, 6, 10), new NetCmd.Env());
            check("Native labor: an old panel cannot edit a replacement work instance",
                !Accepted(result) && a.DefenseWork.MaxWorkers == 4 && Reason(result).Contains("变化"), Reason(result));
            RemovedStructureStates(check, a, b, other);
            PendingCapacityIsAtomic(check, a, b);
            LargeWorkforceFrames(check);
            IncrementalBaselineGeneration(check);
            InstallationOwnership(check, types);
        }
        finally
        {
            Call("Reset"); NetStructureOrders.Reset(); NetPopulation.Import(oldPopulation); NetCoop.ImportStructureOwners(oldStructures);
            foreach (var item in saved) item.Key.SetValue(null, item.Value);
            Restore(types, oldTypes); Restore(instances, oldInstances); Restore(times, oldTimes);
            Restore(peopleIndex, oldPeopleIndex);
            assemblyCount.SetValue(null, oldCount); NetCoop.Enter(owner); Controller = null; Sent.Clear();
        }
    }

    private static void GuestUi(Action<string, bool, string> check, Structure structure)
    {
        var baseline = NetStructureOrders.Baseline();
        Set("GuestMode", (Func<bool>)(() => true)); NetPopulation.GuestMode = () => true;
        NetStructureOrders.GuestMode = () => true;
        foreach (NetMessage message in baseline) NetStructureOrders.Receive(message);
        NetStructureOrders.ApplyPending();
        FieldInfo submit = Bridge == null ? null : Bridge.GetField("Submit");
        if (submit != null) submit.SetValue(null, Delegate.CreateDelegate(submit.FieldType,
            typeof(FullAuditWorkOrdersRegressionTests).GetMethod("Capture", Hidden)));
        var panel = new Panel { _work = structure.DefenseWork }; panel._gameKeysController.IsShifPressed = true;
        object decision = Call("UiPrefix", panel, typeof(Panel).GetMethod("RemoveAllWorkers"), new object[0]);
        if (!(decision is bool) || (bool)decision) panel.RemoveAllWorkers();
        check("Native labor UI: a guest button submits intent without editing the mirrored work",
            panel.LocalEdits == 0 && Sent.Count == 1 && Convert.ToInt32(GameBridge.Member(Sent[0], "Kind")) == 4,
            "localEdits=" + panel.LocalEdits + " sent=" + Sent.Count);
        int sent = Sent.Count; Set("CanSend", (Func<bool>)(() => false));
        decision = Call("UiPrefix", panel, typeof(Panel).GetMethod("DecreaseMaxWorkers"), new object[0]);
        if (!(decision is bool) || (bool)decision) panel.DecreaseMaxWorkers();
        check("Native labor UI: loading or disconnected sessions cannot mutate or queue a local-only edit",
            panel.LocalEdits == 0 && Sent.Count == sent && structure.DefenseWork.MaxWorkers == 4,
            "localEdits=" + panel.LocalEdits + " sent=" + Sent.Count);
        Set("CanSend", (Func<bool>)(() => true));
        Call("UiPrefix", panel, typeof(Panel).GetMethod("Add"), new object[0]);
        check("Native labor UI: Shift-add carries the original ten-worker step",
            Sent.Count == sent + 1 && Convert.ToInt32(GameBridge.Member(Sent[Sent.Count-1], "Amount")) == 10
                && !Equals(GameBridge.Member(Sent[Sent.Count-1], "All"), true), "sent=" + Sent.Count);
        panel._isAlarm = true;
        Call("UiPrefix", panel, typeof(Panel).GetMethod("OnPriorityPressed"), new object[] { 2, true });
        check("Native labor UI: alarm priority and Shift preserve the native batch intent",
            Sent.Count == sent + 2 && Convert.ToInt32(GameBridge.Member(Sent[Sent.Count-1], "Amount")) == 7
                && Equals(GameBridge.Member(Sent[Sent.Count-1], "All"), true), "sent=" + Sent.Count);
        NetStructureOrders.GuestMode = () => false;
    }
    private static void NativePriorityIsolation(Action<string, bool, string> check, Structure a, Structure b, Structure other)
    {
        MethodInfo prefix = typeof(NetPopulation).GetMethod("WorkPriorityChangePrefix");
        MethodInfo finalizer = typeof(NetPopulation).GetMethod("WorkPriorityChangeFinalizer");
        var signal = new PrioritySignal(a.DefenseWork, 3, true);
        object[] args = { Controller, signal, null };
        bool original = prefix == null || (bool)prefix.Invoke(null, args);
        try
        { if (original) typeof(NativeController).GetMethod("OnPriorityChange", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(Controller, new object[] { signal }); }
        finally { if (finalizer != null) finalizer.Invoke(null, new object[] { null, args[2] }); }
        check("Native labor host UI: native AllBuildings propagation stays within the source colony",
            a.DefenseWork.Priority == 3 && b.DefenseWork.Priority == 3 && other.DefenseWork.Priority == 5
                && Controller.Contains(other.DefenseWork), "foreignPriority=" + other.DefenseWork.Priority);
        a.DefenseWork.Priority = b.DefenseWork.Priority = 2; other.DefenseWork.Priority = 5;
    }
    private static void LargeWorkforceFrames(Action<string, bool, string> check)
    {
        // Each roster is within the supported per-work resident and ID limits.
        // Count-only batching used to combine them into an unsendable >8 MiB frame.
        NetStructureOrders.Reset();
        Set("Active", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => false));
        NetStructureOrders.GuestMode = () => false;
        typeof(NetUnits).GetField("_bound", Hidden).SetValue(null, true);
        var peopleIndex = (IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null);
        var structures = new List<object>();
        for (int building = 0; building < 3; building++)
        {
            var structure = new Structure { Id = "labor-large-" + building };
            structure.DefenseWork = new Work(structure);
            typeof(Work).GetField("_maxWorkers", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(structure.DefenseWork, 12000);
            typeof(Work).GetField("_initialMaxWorkers", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(structure.DefenseWork, 12000);
            var workers = (IList)typeof(Work).GetField("_workers", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(structure.DefenseWork);
            for (int person = 0; person < 12000; person++)
            {
                var resident = new Resident { Id = new string('x', 240) + building + "-" + person.ToString("D5") };
                workers.Add(resident); peopleIndex[resident.Id] = resident;
            }
            NetCoop.BindStructure(structure, "p1"); structures.Add(structure);
        }
        NetStructureOrders.Snapshot = () => structures;
        List<NetMessage> packets = NetStructureOrders.Baseline();
        int largest = 0, decoded = 0; bool valid = true;
        foreach (NetMessage packet in packets)
        {
            largest = Math.Max(largest, packet.Payload.Length + 1);
            valid &= packet.Payload.Length + 1 <= NetLink.MaxFrameBytes;
            var reader = new NetReader(packet.Payload); decoded += reader.U16();
        }
        check("Native labor: every supported large-roster baseline frame fits the real transport limit without dropping structures",
            valid && decoded == 3 && packets.Count >= 2,
            "frames=" + packets.Count + " largestBytes=" + largest + " structures=" + decoded);
        foreach (Structure structure in structures)
            ((IList)typeof(Work).GetField("_workers", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(structure.DefenseWork)).Clear();
        Set("GuestMode", (Func<bool>)(() => true)); NetStructureOrders.GuestMode = () => true;
        foreach (NetMessage packet in packets) NetStructureOrders.Receive(packet);
        NetStructureOrders.ApplyPending();
        bool complete = true; int restored = 0;
        for (int building = 0; building < structures.Count; building++)
        {
            Work work = ((Structure)structures[building]).DefenseWork; restored += work.Workers.Count;
            complete &= work.Workers.Count == 12000 && work.Workers[0].Id == new string('x', 240) + building + "-00000"
                && work.Workers[11999].Id == new string('x', 240) + building + "-11999";
        }
        check("Native labor: byte-sized baseline packets restore every complete large worker roster",
            complete && restored == 36000, "restored=" + restored);
    }
    private static void RemovedStructureStates(Action<string, bool, string> check, Structure a, Structure b, Structure other)
    {
        NetStructureOrders.Reset();
        Set("GuestMode", (Func<bool>)(() => false)); NetStructureOrders.GuestMode = () => false;
        NetStructureOrders.Snapshot = () => new List<object> { a };
        List<NetMessage> baseline = NetStructureOrders.Baseline();
        Set("GuestMode", (Func<bool>)(() => true)); NetStructureOrders.GuestMode = () => true;
        NetStructureOrders.Snapshot = () => new List<object>();
        foreach (NetMessage packet in baseline) NetStructureOrders.Receive(packet);
        NetStructureOrders.ApplyPending();
        var pending = (IDictionary)typeof(NetStructureOrders).GetField("Pending", Hidden).GetValue(null);
        bool waiting = pending.Count == 1;
        MethodInfo apply = typeof(NetPatches).GetMethod("ApplyBuildings", Hidden);
        apply.Invoke(null, new object[] { NetCmd.EncBuildings(new List<BuildingOp>
            { new BuildingOp { Op = BuildingOp.OpRemove, Key = a.Id } }) });
        check("Native structure lifecycle: removing a not-yet-materialized building retires its waiting workforce state",
            waiting && pending.Count == 0, "waiting=" + waiting + " pending=" + pending.Count);
        foreach (NetMessage packet in baseline) NetStructureOrders.Receive(packet);
        NetStructureOrders.ApplyPending();
        check("Native structure lifecycle: a delayed state cannot requeue a removed building",
            pending.Count == 0, "pending=" + pending.Count);
        apply.Invoke(null, new object[] { NetCmd.EncBuildings(new List<BuildingOp>
            { new BuildingOp { Op = BuildingOp.OpCreate, Key = a.Id, DraftId = "missing-fixture-draft" } }) });
        foreach (NetMessage packet in baseline) NetStructureOrders.Receive(packet);
        check("Native structure lifecycle: explicit recreation reopens state delivery while its replica is still loading",
            pending.Count == 1, "pending=" + pending.Count);
        NetStructureOrders.Reset();
        Set("GuestMode", (Func<bool>)(() => false)); NetStructureOrders.GuestMode = () => false;
        NetStructureOrders.Snapshot = () => new List<object> { a, b, other };
    }
    private static void PendingCapacityIsAtomic(Action<string, bool, string> check, Structure a, Structure b)
    {
        NetStructureOrders.Reset(); Set("GuestMode", (Func<bool>)(() => false)); NetStructureOrders.GuestMode = () => false;
        NetStructureOrders.Snapshot = () => new List<object> { a, b };
        List<NetMessage> baseline = NetStructureOrders.Baseline();
        var pending = (IDictionary)typeof(NetStructureOrders).GetField("Pending", Hidden).GetValue(null);
        Type state = typeof(NetStructureOrders).GetNestedType("State", BindingFlags.NonPublic);
        for (int i = 0; i < 16383; i++) pending.Add("waiting-fixture-" + i, Activator.CreateInstance(state, true));
        Set("GuestMode", (Func<bool>)(() => true)); NetStructureOrders.GuestMode = () => true;
        bool rejected = false;
        try { foreach (NetMessage packet in baseline) NetStructureOrders.Receive(packet); }
        catch (Exception) { rejected = true; }
        check("Native structure lifecycle: pending-capacity refusal cannot commit the first half of a decoded batch",
            rejected && pending.Count == 16383 && !pending.Contains(a.Id) && !pending.Contains(b.Id),
            "rejected=" + rejected + " pending=" + pending.Count + " firstCommitted=" + pending.Contains(a.Id));
        NetStructureOrders.Reset(); Set("GuestMode", (Func<bool>)(() => false)); NetStructureOrders.GuestMode = () => false;
    }
    private static void InstallationOwnership(Action<string, bool, string> check, IDictionary types)
    {
        var previous = new HashSet<string>(HarmonyLib.Harmony.Active);
        try
        {
            types["UI.InfoPanels.WorkersCountChanger"] = typeof(Panel);
            types["Gameplay.Units.Player.Workers.WorkSystem.WorkBase"] = typeof(Work);
            new HarmonyLib.Harmony("labor-fixture-other-owner").Patch(typeof(Panel).GetMethod("Add"), null, null);
            Call("Install"); int first = HarmonyLib.Harmony.CountFor("ifz.modpack.work-orders");
            Call("Install"); int second = HarmonyLib.Harmony.CountFor("ifz.modpack.work-orders");
            check("Native labor lifecycle: reapplying installs each native control once and keeps other owners' patches",
                first == 9 && second == 9 && HarmonyLib.Harmony.CountFor("labor-fixture-other-owner") == 1,
                "first=" + first + " second=" + second);
            Call("RemoveAll");
            var panel = new Panel();
            bool original = (bool)Call("UiPrefix", panel, typeof(Panel).GetMethod("Add"), new object[0]);
            if (original) panel.Add();
            check("Native labor lifecycle: removal restores the native button and preserves unrelated patch ownership",
                panel.LocalEdits == 1 && HarmonyLib.Harmony.CountFor("ifz.modpack.work-orders") == 0
                    && HarmonyLib.Harmony.CountFor("labor-fixture-other-owner") == 1,
                "localEdits=" + panel.LocalEdits);
        }
        finally
        { HarmonyLib.Harmony.Active.Clear(); foreach (string entry in previous) HarmonyLib.Harmony.Active.Add(entry); }
    }
    private static void IncrementalBaselineGeneration(Action<string, bool, string> check)
    {
        Set("GuestMode", (Func<bool>)(() => false)); NetStructureOrders.GuestMode = () => false;
        ResidentIdReads = 0;
        IEnumerable<NetMessage> source = typeof(NetStructureOrders).GetMethod("BaselineStream") == null
            ? NetStructureOrders.Baseline()
            : (IEnumerable<NetMessage>)typeof(NetStructureOrders).GetMethod("BaselineStream").Invoke(null, null);
        check("Native baseline generation: opening a stream does not eagerly enumerate all resident IDs",
            ResidentIdReads == 0, "residentIdsRead=" + ResidentIdReads);
        IEnumerator<NetMessage> iterator = source.GetEnumerator(); bool next = iterator.MoveNext();
        check("Native baseline generation: a large roster yields a frame boundary after a bounded slice",
            next && iterator.Current == null && ResidentIdReads > 0 && ResidentIdReads <= 256,
            "residentIdsRead=" + ResidentIdReads + " yielded=" + next);
        int read = ResidentIdReads; iterator.Dispose(); bool after = iterator.MoveNext();
        check("Native baseline generation: cancellation stops native roster work immediately",
            ResidentIdReads == read, "residentIdsRead=" + ResidentIdReads + " movedAfterDispose=" + after);
        var packets = new List<NetMessage>();
        foreach (NetMessage packet in NetStructureOrders.BaselineStream()) if (packet != null) packets.Add(packet);
        List<object> structures = NetStructureOrders.Snapshot();
        foreach (Structure structure in structures)
            ((IList)typeof(Work).GetField("_workers", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(structure.DefenseWork)).Clear();
        Set("GuestMode", (Func<bool>)(() => true)); NetStructureOrders.GuestMode = () => true;
        foreach (NetMessage packet in packets) NetStructureOrders.Receive(packet); NetStructureOrders.ApplyPending();
        int restored = 0; bool complete = packets.Count == 3;
        for (int building = 0; building < structures.Count; building++)
        {
            Work work = ((Structure)structures[building]).DefenseWork; restored += work.Workers.Count;
            complete &= work.Workers.Count == 12000 && work.Workers[0].Id == new string('x', 240) + building + "-00000"
                && work.Workers[11999].Id == new string('x', 240) + building + "-11999";
        }
        check("Native baseline generation: completing the incremental source restores all native worker identities without truncation",
            complete && restored == 36000, "frames=" + packets.Count + " restored=" + restored);
    }
    private static Dictionary<object, object> Snapshot(IDictionary values)
    { var result = new Dictionary<object, object>(); foreach (DictionaryEntry e in values) result[e.Key] = e.Value; return result; }
    private static void Restore(IDictionary values, Dictionary<object, object> saved)
    { values.Clear(); foreach (var e in saved) values[e.Key] = e.Value; }
}
