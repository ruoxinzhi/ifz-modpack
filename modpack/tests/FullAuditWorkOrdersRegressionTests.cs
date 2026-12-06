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
        public string Id { get; set; }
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
        public void Add(Work work) { _works.Add(work); }
        private void AssignWorkers(AssignSignal signal)
        {
            AssignCalls++;
            for (int i = 0; i < signal.Amount; i++) NetPopulation.AssignWorkerPrefix(this, signal.WorkBase);
        }
        private void OnPriorityChange(PrioritySignal signal)
        {
            PriorityCalls++;
            if (!signal.AllBuildings) { signal.WorkBase.Priority = signal.NewPriority; return; }
            foreach (Work work in _works)
                if (((Structure)work.GetRelatedStructure()).Draft.Id == ((Structure)signal.WorkBase.GetRelatedStructure()).Draft.Id)
                    work.Priority = signal.NewPriority;
        }
        public bool Contains(Work work) { return _works.Contains(work); }
    }
    private static NativeController Controller;
    private sealed class Keys { public bool IsShifPressed { get; set; } }
    private sealed class Panel
    {
        public Work _work; public Keys _gameKeysController = new Keys(); public int LocalEdits, Refreshes;
        public void Add() { LocalEdits++; }
        public void Remove() { LocalEdits++; _work.RemoveWorker(); }
        public void AddMaxWorkers() { LocalEdits++; }
        public void RemoveAllWorkers() { LocalEdits++; _work.RemoveAllWorkers(); }
        public void IncreaseMaxWorkers() { LocalEdits++; _work.MaxWorkers++; }
        public void DecreaseMaxWorkers() { LocalEdits++; _work.MaxWorkers--; }
        public void OnPriorityPressed(int priority, bool leftButton) { LocalEdits++; _work.Priority = priority; }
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
    { return new NetMessage(NetMsg.Command, new NetWriter().U16(43001).U8(26).Text(s.Id).Text("DefenseWork").I32(generation).U8(kind).I32(amount).Bool(all).Build()); }
    private static bool Accepted(NetMessage result)
    { var reader = new NetReader(result.Payload); reader.U16(); return reader.Bool(); }
    private static string Reason(NetMessage result)
    { var reader = new NetReader(result.Payload); reader.U16(); reader.Bool(); return reader.Text(); }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type t in new[] { typeof(NetStructureOrders), typeof(NetPopulation) })
            foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                if (!f.IsLiteral && !f.IsInitOnly) saved[f] = f.GetValue(null);
        if (Bridge != null) foreach (FieldInfo f in Bridge.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            if (!f.IsLiteral && !f.IsInitOnly) saved[f] = f.GetValue(null);
        var oldStructures = NetCoop.ExportStructureOwners(); var oldPopulation = NetPopulation.Export();
        string owner = NetCoop.CurrentOwner;
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        IDictionary instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        var oldTypes = Snapshot(types); var oldInstances = Snapshot(instances); var oldTimes = Snapshot(times);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden); object oldCount = assemblyCount.GetValue(null);
        try
        {
            Call("Reset"); NetStructureOrders.Reset(); NetPopulation.Reset(); Sent.Clear();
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
            }
            NetCoop.Enter("p1"); int generation = Generation(a);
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
                !Accepted(result) && other.DefenseWork.MaxWorkers == 4, Reason(result));
            result = NetCmd.Execute(Order(a, generation, 1, int.MaxValue), new NetCmd.Env());
            check("Native labor: malformed worker amounts never reach the native assignment loop",
                !Accepted(result) && a.DefenseWork.Workers.Count == 0, Reason(result));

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
            Set("GuestMode", (Func<bool>)(() => false)); NetPopulation.GuestMode = () => false; NetStructureOrders.GuestMode = () => false;
            a.DefenseWork = new Work(a); Generation(a);
            result = NetCmd.Execute(Order(a, generation, 6, 10), new NetCmd.Env());
            check("Native labor: an old panel cannot edit a replacement work instance",
                !Accepted(result) && a.DefenseWork.MaxWorkers == 4, Reason(result));
        }
        finally
        {
            Call("Reset"); NetStructureOrders.Reset(); NetPopulation.Import(oldPopulation); NetCoop.ImportStructureOwners(oldStructures);
            foreach (var item in saved) item.Key.SetValue(null, item.Value);
            Restore(types, oldTypes); Restore(instances, oldInstances); Restore(times, oldTimes);
            assemblyCount.SetValue(null, oldCount); NetCoop.Enter(owner); Controller = null; Sent.Clear();
        }
    }

    private static void GuestUi(Action<string, bool, string> check, Structure structure)
    {
        Set("GuestMode", (Func<bool>)(() => true)); NetPopulation.GuestMode = () => true;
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
    }
    private static Dictionary<object, object> Snapshot(IDictionary values)
    { var result = new Dictionary<object, object>(); foreach (DictionaryEntry e in values) result[e.Key] = e.Value; return result; }
    private static void Restore(IDictionary values, Dictionary<object, object> saved)
    { values.Clear(); foreach (var e in saved) values[e.Key] = e.Value; }
}
