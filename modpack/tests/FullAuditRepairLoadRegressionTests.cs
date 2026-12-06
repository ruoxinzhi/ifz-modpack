using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using IFZ.ModPack;
using Newtonsoft.Json;
using UnityEngine;

internal static class FullAuditRepairLoadRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private const string HookId = "ifz.modpack.gameplay.persistence|Serialization.SaveLoaders.WorkSerializer.";

    public static void Run(Action<string, bool, string> check)
    {
        Case(check, "Empty saved repair keeps the native worker idle before a room exists", f =>
        {
            var p = f.Person("idle", 0); var saved = f.Repair("empty", 1);
            f.Load(saved);
            return saved.Work.Workers.Count == 0 && p.CurrentWork == null && f.Controller.AvailableWorkers.Contains(p);
        });
        Case(check, "Saved repair restores its named worker rather than the closest idle worker", f =>
        {
            var near = f.Person("near", 0); var named = f.Person("named", 20);
            var saved = f.Repair("named-job", 1, named.Id); f.Load(saved);
            return saved.Work.Workers.SequenceEqual(new[] { named }) && near.CurrentWork == null
                && ReferenceEquals(named.CurrentWork, saved.Work);
        });
        Case(check, "A saved full repair registers its worker in the dispatcher created by native Restart", f =>
        {
            var named = f.Person("nearest-named", 0); var saved = f.Repair("full", 1, named.Id);
            f.Load(saved);
            return saved.Work.Workers.SequenceEqual(new[] { named }) && saved.Work.Dispatcher.Workers.Contains(named)
                && named.ResourceAssignments == 1 && named.WorkAssignments == 1;
        });
        Case(check, "Saved manual capacity is applied before restoring a roster larger than the draft default", f =>
        {
            var a = f.Person("capacity-a", 0); var b = f.Person("capacity-b", 1);
            var saved = f.Repair("capacity", 1, a.Id, b.Id); saved.MaxWorkers = 2; f.Load(saved);
            return saved.Work.MaxWorkers == 2 && saved.Work.Workers.SequenceEqual(new[] { a, b })
                && saved.Work.Dispatcher.Workers.SetEquals(new[] { a, b });
        });
        Case(check, "Restoring manual capacity does not refill a deliberately empty saved roster", f =>
        {
            f.Person("capacity-idle", 0); var saved = f.Repair("capacity-empty", 1);
            saved.MaxWorkers = 2; f.Load(saved);
            return saved.Work.MaxWorkers == 2 && saved.Work.Workers.Count == 0;
        });
        Case(check, "Restoration retains native activation, state, material, progress and assignment side effects", f =>
        {
            var p = f.Person("side-effects", 0); var saved = f.Repair("side-effects-job", 1, p.Id);
            saved.Progress = .375f; saved.UsedWood = 4; f.Load(saved);
            return saved.Structure.StateChanges == 1 && saved.Structure.State == "Repairing"
                && f.Controller.Works.Contains(saved.Work) && saved.Work.Activations == 1
                && saved.Work.Restarts == 2 && saved.Work.UsedWood == 4 && saved.Work.Progress == .375f
                && p.WorkAssignments == 1 && p.ResourceAssignments == 1 && f.Controller.AssignedEvents == 1
                && !f.Controller.AvailableWorkers.Contains(p);
        });
        Case(check, "Two owners restore independent repair rosters before ownership sidecar import", f =>
        {
            var a = f.Person("owner-a", 0); var b = f.Person("owner-b", 100); var idle = f.Person("owner-idle", 1);
            var one = f.Repair("owner-job-a", 1, a.Id); one.Structure.Position = new Vector3(100, 0, 0);
            var two = f.Repair("owner-job-b", 1, b.Id);
            f.Load(one, two);
            var owners = new NetPopulation.SaveData(); owners.People[a.Id] = "p1"; owners.People[b.Id] = "p2";
            owners.People[idle.Id] = "p0"; NetPopulation.Import(owners);
            NetCoop.BindStructure(one.Structure, "p1"); NetCoop.BindStructure(two.Structure, "p2");
            f.Online(false);
            return one.Work.Workers.SequenceEqual(new[] { a }) && two.Work.Workers.SequenceEqual(new[] { b })
                && idle.CurrentWork == null && NetPopulation.OwnerOf(a) == "p1" && NetPopulation.OwnerOf(b) == "p2";
        });
        Case(check, "An active room cannot reject a saved direct assignment before late ownership import", f =>
        {
            var p = f.Person("early-owned", 0); var saved = f.Repair("early-owner-job", 1, p.Id);
            NetCoop.BindStructure(saved.Structure, "p2"); NetPopulation.Bind(p, "p1"); f.Online(false);
            f.Load(saved);
            return saved.Work.Workers.SequenceEqual(new[] { p }) && ReferenceEquals(p.CurrentWork, saved.Work);
        });
        Case(check, "The native loader scope survives Task.Yield without leaking into its caller", f =>
        {
            var p = f.Person("async-idle", 0); var saved = f.Repair("async-empty", 1);
            var serializer = f.Serializer(saved); serializer.BeforeWorks = new TaskCompletionSource<bool>();
            Task loading = serializer.Load();
            var unrelated = new NativeWork(f.Controller, new NativeStructure { Id = "unrelated" }, 1);
            f.Controller.AssignOne(unrelated);
            bool callerFree = ReferenceEquals(p.CurrentWork, unrelated);
            unrelated.ReleaseAll(); serializer.BeforeWorks.SetResult(true); loading.GetAwaiter().GetResult();
            return callerFree && saved.Work.Workers.Count == 0 && p.CurrentWork == null;
        });
        Case(check, "A faulted asynchronous restore preserves the original failure and releases assignment gating", f =>
        {
            var p = f.Person("failed-load-idle", 0); var saved = f.Repair("failed-load", 1);
            var serializer = f.Serializer(saved); serializer.FailAfterYield = true;
            bool failed = false;
            try { serializer.Load().GetAwaiter().GetResult(); }
            catch (InvalidOperationException e) { failed = e.Message == "native load failure"; }
            var ordinary = new NativeWork(f.Controller, new NativeStructure { Id = "after-failure" }, 1);
            f.Controller.AssignOne(ordinary);
            return failed && ReferenceEquals(p.CurrentWork, ordinary);
        });
        Case(check, "Missing saved workers do not turn into nearest-worker replacements", f =>
        {
            var idle = f.Person("missing-worker-idle", 0); var saved = f.Repair("missing-worker", 1, "absent-person");
            f.Load(saved); return saved.Work.Workers.Count == 0 && idle.CurrentWork == null;
        });
        Case(check, "A missing saved structure remains skipped by the native loader", f =>
        {
            var idle = f.Person("missing-structure-idle", 0); var saved = f.Repair("missing-structure", 1);
            saved.Structure = null; f.Load(saved); return saved.Work == null && idle.CurrentWork == null;
        });
        Case(check, "Legacy manual work management retains the native draft worker limit", f =>
        {
            f.Management.WorkManagement = 0; var p = f.Person("legacy-named", 10);
            var saved = f.Repair("legacy-management", 1, p.Id); saved.MaxWorkers = 0; f.Load(saved);
            return saved.Work.MaxWorkers == 1 && saved.Work.Workers.SequenceEqual(new[] { p });
        });
        Case(check, "Zero saved capacity and a suspended repair retain an empty authoritative roster", f =>
        {
            var p = f.Person("suspended-idle", 0); var saved = f.Repair("suspended", 1);
            saved.MaxWorkers = 0; saved.IsSuspended = true; f.Load(saved);
            return saved.Work.MaxWorkers == 0 && saved.Work.IsSuspended && saved.Work.Workers.Count == 0 && p.CurrentWork == null;
        });
        Case(check, "Native work metadata refusal exposes a missing management binding", f =>
        {
            var saved = f.Repair("missing-management", 1); var serializer = f.Serializer(saved);
            serializer._gameCustomize = null;
            try { serializer.Load().GetAwaiter().GetResult(); return false; }
            catch (InvalidOperationException) { return true; }
        });
        Case(check, "Native work metadata refusal exposes invalid negative saved capacity", f =>
        {
            var saved = f.Repair("invalid-capacity", 1); saved.MaxWorkers = -1;
            try { f.Load(saved); return false; }
            catch (System.IO.InvalidDataException) { return true; }
        });
        Case(check, "Outside restoration a host selects only the nearest citizen of the task owner", f =>
        {
            var host = f.Person("ordinary-host", 0); var mine = f.Person("ordinary-owner", 10);
            var home = new NativeStructure { Id = "ordinary-owned-job" };
            NetCoop.BindStructure(home, "p2"); NetPopulation.Bind(mine, "p2"); NetPopulation.Bind(host, "p0");
            f.Online(false); var work = new NativeWork(f.Controller, home, 1); f.Controller.AssignOne(work);
            return work.Workers.SequenceEqual(new[] { mine }) && host.CurrentWork == null;
        });
        Case(check, "A late joining guest cannot use the loader fix to assign ordinary local workers", f =>
        {
            var p = f.Person("late-guest", 0); f.Online(true);
            var work = new NativeWork(f.Controller, new NativeStructure { Id = "late-guest-job" }, 1);
            f.Controller.AssignOne(work); return !work.AddWorker(p) && p.CurrentWork == null;
        });
        Case(check, "Single player ordinary repair creation still runs native automatic assignment", f =>
        {
            var p = f.Person("single-player", 0);
            var work = new NativeWork(f.Controller, new NativeStructure { Id = "single-player-job" }, 1);
            work.Activate(); f.Controller.AssignWorkers(work, 1);
            return work.Workers.SequenceEqual(new[] { p }) && work.Dispatcher.Workers.Contains(p);
        });
        Case(check, "Disabling the mod restores the original native loading behavior", f =>
        {
            GameplayPersistence.Apply(new ModPackConfig { Enabled = false });
            var p = f.Person("unpatched-idle", 0); var saved = f.Repair("unpatched-empty", 1); f.Load(saved);
            return saved.Work.Workers.SequenceEqual(new[] { p }) && saved.Work.Dispatcher.Workers.Count == 0;
        });
        Case(check, "A native repair checkpoint can restore twice without adding or borrowing citizens", f =>
        {
            var named = f.Person("roundtrip-named", 20); var idle = f.Person("roundtrip-idle", 0);
            var saved = f.Repair("roundtrip", 1, named.Id); f.Load(saved);
            string paper = JsonConvert.SerializeObject(new { Ids = saved.Work.Workers.Select(p => p.Id).ToArray(),
                saved.Work.MaxWorkers, saved.Work.Progress, saved.Work.UsedWood });
            var copy = Newtonsoft.Json.Linq.JObject.Parse(paper); saved.Work.ReleaseAll();
            var next = f.Repair("roundtrip-second", 1, copy["Ids"].Values<string>().ToArray());
            next.MaxWorkers = (int)copy["MaxWorkers"]; f.Load(next);
            return next.Work.Workers.SequenceEqual(new[] { named }) && idle.CurrentWork == null
                && next.Work.Dispatcher.Workers.SetEquals(new[] { named });
        });
        Case(check, "Native completion imports the saved ownership sidecar after named repair restoration", f =>
        {
            string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ifz-repair-sidecar-" + Guid.NewGuid().ToString("N"));
            try
            {
                var named = f.Person("sidecar-named", 20); var idle = f.Person("sidecar-idle", 0);
                var saved = f.Repair("sidecar-job", 1, named.Id);
                NetCoop.BindStructure(saved.Structure, "p2"); NetPopulation.Bind(named, "p2"); NetPopulation.Bind(idle, "p0");
                System.IO.Directory.CreateDirectory(directory); NetCoop.WriteSaveSnapshot(directory, NetCoop.CaptureSaveSnapshot());
                NetPopulation.Reset(); NetCoop.ImportStructureOwners(null);
                f.Load(saved);
                typeof(GameplayPersistence).GetField("_loadingDirectory", Hidden).SetValue(null, directory);
                GameplayPersistence.NativeLoadedPostfix(true);
                return saved.Work.Workers.SequenceEqual(new[] { named }) && idle.CurrentWork == null
                    && NetPopulation.OwnerOf(named) == "p2" && NetCoop.OwnerOfStructure(saved.Structure) == "p2";
            }
            finally { if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true); }
        });
        Case(check, "Nested native restore scopes retain the outer scope through an inner synchronous failure", f =>
        {
            var p = f.Person("nested", 0); var work = new NativeWork(f.Controller, new NativeStructure { Id = "nested-job" }, 1);
            object outer, inner; GameplayPersistence.NativeWorkLoadPrefix(out outer);
            try
            {
                GameplayPersistence.NativeWorkLoadPrefix(out inner);
                var error = new InvalidOperationException("nested failure");
                Exception propagated = GameplayPersistence.NativeWorkLoadFinalizer(error, inner);
                f.Controller.AssignOne(work);
                if (!ReferenceEquals(error, propagated) || work.Workers.Count != 0) return false;
            }
            finally { GameplayPersistence.NativeWorkLoadPostfix(outer); }
            f.Controller.AssignOne(work); return work.Workers.SequenceEqual(new[] { p });
        });
        Case(check, "Cancelled native restoration does not suppress subsequent native assignment", f =>
        {
            var p = f.Person("cancelled-idle", 0); var serializer = f.Serializer(f.Repair("cancelled-job", 1));
            serializer.CancelAfterYield = true; bool cancelled = false;
            try { serializer.Load().GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelled = true; }
            var work = new NativeWork(f.Controller, new NativeStructure { Id = "after-cancel" }, 1);
            f.Controller.AssignOne(work); return cancelled && work.Workers.SequenceEqual(new[] { p });
        });
        Case(check, "Two pending native restores retain separate scopes when they complete out of order", f =>
        {
            var p = f.Person("parallel-idle", 0); var one = f.Repair("pending-one", 1); var two = f.Repair("pending-two", 1);
            var a = f.Serializer(one); var b = f.Serializer(two);
            a.BeforeWorks = new TaskCompletionSource<bool>(); b.BeforeWorks = new TaskCompletionSource<bool>();
            Task first = a.Load(), second = b.Load();
            b.BeforeWorks.SetResult(true); second.GetAwaiter().GetResult();
            a.BeforeWorks.SetResult(true); first.GetAwaiter().GetResult();
            var ordinary = new NativeWork(f.Controller, new NativeStructure { Id = "after-parallel" }, 1); f.Controller.AssignOne(ordinary);
            return one.Work.Workers.Count == 0 && two.Work.Workers.Count == 0 && ordinary.Workers.SequenceEqual(new[] { p });
        });
        Case(check, "Native world reset invalidates a captured restoration scope", f =>
        {
            var p = f.Person("reset-idle", 0); var work = new NativeWork(f.Controller, new NativeStructure { Id = "after-reset" }, 1);
            object state; GameplayPersistence.NativeWorkLoadPrefix(out state);
            try
            {
                GameplayPersistence.ResetSession(); f.Controller.AssignOne(work); return work.Workers.SequenceEqual(new[] { p });
            }
            finally { GameplayPersistence.NativeWorkLoadPostfix(state); }
        });
        Case(check, "Disabling multiplayer leaves empty native repair restoration protected", f =>
        {
            f.Controller.PopulationHooksEnabled = false; var p = f.Person("no-network-idle", 0);
            var saved = f.Repair("no-network-empty", 1); f.Load(saved);
            return saved.Work.Workers.Count == 0 && p.CurrentWork == null;
        });
        Case(check, "Disabling multiplayer still registers a restored named worker after native Restart", f =>
        {
            f.Controller.PopulationHooksEnabled = false; var p = f.Person("no-network-named", 0);
            var saved = f.Repair("no-network-full", 1, p.Id); f.Load(saved);
            return saved.Work.Workers.SequenceEqual(new[] { p }) && saved.Work.Dispatcher.Workers.SetEquals(new[] { p })
                && p.WorkAssignments == 1;
        });
        Case(check, "Disabling multiplayer retains native automatic assignment outside restoration", f =>
        {
            f.Controller.PopulationHooksEnabled = false; var p = f.Person("no-network-ordinary", 0);
            var work = new NativeWork(f.Controller, new NativeStructure { Id = "no-network-ordinary-job" }, 1);
            f.Controller.AssignOne(work); return work.Workers.SequenceEqual(new[] { p });
        });
    }

    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> run)
    {
        using (var f = new Fixture())
        {
            try { check("Repair load: " + name, run(f), f.Describe()); }
            catch (Exception e) { check("Repair load: " + name, false, e.ToString()); }
        }
    }

    internal static bool Hooked(string method)
    { return Harmony.Active.Any(key => key.StartsWith(HookId + method + "|", StringComparison.Ordinal)); }
    internal static bool AutomaticHooked()
    { return Harmony.Active.Any(key => key.StartsWith("ifz.modpack.gameplay.persistence|Gameplay.Units.Workers.WorkSystem.WorkController.AssignWorker|", StringComparison.Ordinal)); }
    internal static void Invoke(string name, params object[] args)
    {
        try { typeof(GameplayPersistence).GetMethod(name).Invoke(null, args); }
        catch (TargetInvocationException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ModPackConfig _oldConfig = (ModPackConfig)typeof(GameplayPersistence).GetField("_config", Hidden).GetValue(null);
        private readonly Func<bool> _active = NetPopulation.Active, _guest = NetPopulation.GuestMode;
        private readonly NetPopulation.SaveData _people = NetPopulation.Export();
        private readonly Dictionary<string, string> _structures = NetCoop.ExportStructureOwners();
        private readonly bool _loading = Ifz.SaveHandler.LoadingData;
        private readonly string _loadingDirectory = (string)typeof(GameplayPersistence).GetField("_loadingDirectory", Hidden).GetValue(null);
        public readonly NativeManagement Management = new NativeManagement { WorkManagement = 1 };
        public readonly NativeController Controller = new Gameplay.Units.Workers.WorkSystem.WorkController();
        public Fixture()
        {
            NetPopulation.Reset(); NetCoop.ImportStructureOwners(null);
            NetPopulation.Active = () => false; NetPopulation.GuestMode = () => false;
            Ifz.SaveHandler.LoadingData = true; GameplayPersistence.Apply(new ModPackConfig { Enabled = true });
        }
        public NativePerson Person(string id, float x)
        { var person = new NativePerson { Id = id, Position = new Vector3(x, 0, 0), Controller = Controller }; Controller.AvailableWorkers.Add(person); return person; }
        public NativeSave Repair(string id, int capacity, params string[] ids)
        { return new NativeSave { Structure = new NativeStructure { Id = id }, DraftCapacity = capacity, MaxWorkers = capacity, AssignedWorkers = ids }; }
        public Serialization.SaveLoaders.WorkSerializer Serializer(params NativeSave[] saves)
        { return new Serialization.SaveLoaders.WorkSerializer { _gameCustomize = Management, Controller = Controller, Saves = saves }; }
        public void Load(params NativeSave[] saves) { Serializer(saves).Load().GetAwaiter().GetResult(); }
        public void Online(bool guest) { NetPopulation.Active = () => true; NetPopulation.GuestMode = () => guest; }
        public string Describe() { return "available=" + Controller.AvailableWorkers.Count + " works=" + Controller.Works.Count + " assignedEvents=" + Controller.AssignedEvents; }
        public void Dispose()
        {
            GameplayPersistence.Apply(_oldConfig); Ifz.SaveHandler.LoadingData = _loading;
            typeof(GameplayPersistence).GetField("_loadingDirectory", Hidden).SetValue(null, _loadingDirectory);
            NetPopulation.Import(_people); NetCoop.ImportStructureOwners(_structures);
            NetPopulation.Active = _active; NetPopulation.GuestMode = _guest;
        }
    }

    internal sealed class NativeManagement { public int WorkManagement; }
    internal sealed class NativePerson
    {
        public string Id; public Vector3 Position; public NativeController Controller; public NativeWork CurrentWork;
        public int WorkAssignments, ResourceAssignments;
        public void Assign(NativeWork work)
        {
            if (CurrentWork != null) CurrentWork.Release(this);
            CurrentWork = work; work.Dispatcher.Workers.Add(this); ResourceAssignments++; WorkAssignments++;
            Controller.AvailableWorkers.Remove(this); Controller.AssignedEvents++;
        }
    }
    internal sealed class NativeStructure
    {
        public string Id; public Vector3 Position; public int StateChanges; public string State = "Completed";
        public string GetId() { return Id; }
    }
    internal sealed class NativeSave
    {
        public NativeStructure Structure; public int DraftCapacity, MaxWorkers, UsedWood;
        public float Progress; public bool IsSuspended; public string[] AssignedWorkers; public NativeWork Work;
    }
    internal sealed class NativeDispatcher { public readonly HashSet<NativePerson> Workers = new HashSet<NativePerson>(); }
    internal class NativeController
    {
        public readonly HashSet<NativePerson> AvailableWorkers = new HashSet<NativePerson>();
        public readonly List<NativeWork> Works = new List<NativeWork>();
        public int AssignedEvents;
        public bool PopulationHooksEnabled = true;
        public void AssignOne(NativeWork work)
        {
            if (AutomaticHooked())
            {
                var gate = typeof(GameplayPersistence).GetMethod("NativeAutomaticAssignmentPrefix");
                if (!(bool)gate.Invoke(null, null)) return;
            }
            if (PopulationHooksEnabled && !NetPopulation.AssignWorkerPrefix(this, work)) return;
            NativePerson person = AvailableWorkers.OrderBy(p => Distance(p.Position, work.GetPosition())).FirstOrDefault();
            if (person != null) work.AddWorker(person);
        }
        public void AssignWorkers(NativeWork work, int amount)
        { for (int i = 0; i < amount; i++) AssignOne(work); }
        private static float Distance(Vector3 a, Vector3 b) { return (a.x - b.x) * (a.x - b.x) + (a.z - b.z) * (a.z - b.z); }
    }
    internal sealed class NativeWork
    {
        private int _maxWorkers; private readonly NativeController _controller; private readonly NativeStructure _structure;
        public readonly List<NativePerson> Workers = new List<NativePerson>();
        public NativeDispatcher Dispatcher; public int Activations, Restarts, UsedWood; public float Progress; public bool IsSuspended;
        public NativeWork(NativeController controller, NativeStructure structure, int capacity)
        { _controller = controller; _structure = structure; _maxWorkers = capacity; Restart(); }
        public int MaxWorkers
        {
            get { return _maxWorkers; }
            set
            {
                int previous = _maxWorkers; _maxWorkers = Math.Max(0, value);
                if (_maxWorkers > previous) _controller.AssignWorkers(this, _maxWorkers - previous);
                while (Workers.Count > _maxWorkers) Release(Workers[0]);
            }
        }
        public object GetRelatedStructure() { return _structure; }
        public Vector3 GetPosition() { return _structure.Position; }
        public void Activate() { Activations++; _controller.Works.Add(this); }
        public void Restart() { Restarts++; Dispatcher = new NativeDispatcher(); Progress = 0; }
        public bool AddWorker(NativePerson person)
        {
            bool result = false;
            if (!NetPopulation.AssignmentPrefix(this, person, ref result)) return result;
            if (Workers.Contains(person) || Workers.Count >= MaxWorkers) return false;
            Workers.Add(person); person.Assign(this); return true;
        }
        public void Release(NativePerson person)
        { Workers.Remove(person); Dispatcher.Workers.Remove(person); person.CurrentWork = null; _controller.AvailableWorkers.Add(person); }
        public void ReleaseAll() { foreach (var person in Workers.ToArray()) Release(person); }
    }
}

namespace Gameplay.Units.Workers.WorkSystem
{
    internal sealed class WorkController : FullAuditRepairLoadRegressionTests.NativeController
    {
        private void AssignWorker(FullAuditRepairLoadRegressionTests.NativeWork work) { AssignOne(work); }
    }
}

namespace Serialization.SaveLoaders
{
    // The native ordering and side effects are characterized from Ifz WorkSerializer 114-167/906-936,
    // RepairingState 57-69, WorkController 291-295/505-542 and WorkModule 239-249.
    internal sealed class WorkSerializer
    {
        public FullAuditRepairLoadRegressionTests.NativeManagement _gameCustomize;
        public FullAuditRepairLoadRegressionTests.NativeController Controller;
        public FullAuditRepairLoadRegressionTests.NativeSave[] Saves;
        public TaskCompletionSource<bool> BeforeWorks; public bool FailAfterYield, CancelAfterYield;
        public Task Load()
        {
            object[] state = { null }; bool hooked = FullAuditRepairLoadRegressionTests.Hooked("Load");
            if (hooked) FullAuditRepairLoadRegressionTests.Invoke("NativeWorkLoadPrefix", state);
            Task result;
            try { result = LoadNative(); }
            catch (Exception error)
            {
                if (hooked) FullAuditRepairLoadRegressionTests.Invoke("NativeWorkLoadFinalizer", error, state[0]);
                throw;
            }
            if (hooked) FullAuditRepairLoadRegressionTests.Invoke("NativeWorkLoadPostfix", state[0]);
            return result;
        }
        private async Task LoadNative()
        {
            var people = Controller.AvailableWorkers.ToArray();
            await Task.Yield();
            if (BeforeWorks != null) await BeforeWorks.Task;
            if (FailAfterYield) throw new InvalidOperationException("native load failure");
            if (CancelAfterYield) throw new OperationCanceledException("native load cancelled");
            foreach (var saved in Saves)
            {
                var work = GetWorkBase(saved); if (work == null) continue;
                if (FullAuditRepairLoadRegressionTests.Hooked("GetWorkBase"))
                    FullAuditRepairLoadRegressionTests.Invoke("NativeWorkPreparedPostfix", this, saved, work);
                foreach (var person in people) if (saved.AssignedWorkers.Contains(person.Id)) work.AddWorker(person);
                if (_gameCustomize != null && _gameCustomize.WorkManagement == 1) work.MaxWorkers = saved.MaxWorkers;
                work.IsSuspended = saved.IsSuspended; work.Progress = saved.Progress;
            }
            await Task.Yield();
        }
        private FullAuditRepairLoadRegressionTests.NativeWork GetWorkBase(FullAuditRepairLoadRegressionTests.NativeSave saved)
        {
            if (saved.Structure == null) return null;
            saved.Structure.StateChanges++; saved.Structure.State = "Repairing";
            var work = new FullAuditRepairLoadRegressionTests.NativeWork(Controller, saved.Structure, saved.DraftCapacity);
            saved.Work = work; work.Activate(); Controller.AssignWorkers(work, saved.DraftCapacity);
            work.UsedWood = saved.UsedWood; work.Restart(); return work;
        }
    }
}
