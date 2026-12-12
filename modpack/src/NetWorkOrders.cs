using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>Native building workforce controls, adjudicated in the host's world.</summary>
    public static class NetWorkOrders
    {
        public const byte Add = 1, Remove = 2, Fill = 3, Clear = 4, Increase = 5, Decrease = 6, Priority = 7;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.work-orders";
        private const int MaxWorkers = 16384;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly string[] Slots = { "DefenseWork", "ProductionWork", "BuildWork", "RepairWork",
            "ExtraAdaptationWork", "DeconstructWork", "CustomizationRepairWork", "CustomizationWork",
            "ResearchWork", "ForecastWork", "HandymanWork", "CarWorkshopWork", "ForesterWork", "SawmillWork",
            "MendWork", "CollectingWork", "PlantExplosivesWork", "ScavengeWork", "DeadaptationWork", "CurrentWork" };
        public sealed class Intent
        {
            public string Key = "", Slot = "";
            public int Generation, Amount;
            public byte Kind;
            public bool All;
        }
        internal sealed class WorkState
        {
            public string Slot, Type;
            public int Generation, Maximum, Initial, Priority, Tired;
            public readonly List<string> People = new List<string>();
            public WeakReference Native;
        }
        private sealed class HostWork
        { public WeakReference Native; public int Generation; }
        private static readonly Dictionary<string, Dictionary<string, HostWork>> Host =
            new Dictionary<string, Dictionary<string, HostWork>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<WorkState>> Guest =
            new Dictionary<string, List<WorkState>>(StringComparer.Ordinal);
        private static readonly List<WeakReference> Panels = new List<WeakReference>();
        private static int _generation;
        public static Func<bool> Active, GuestMode, CanSend;
        public static Func<string> MySeat;
        public static Action<Intent> Submit;
        public static Action<string> Say;
        private static bool IsActive() { return Active != null && Active(); }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }
        private static void Notify(string text) { if (Say != null) Say(text); }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId);
            Type panel = ReflectionUtil.FindType("UI.InfoPanels.WorkersCountChanger");
            int count = 0;
            if (panel != null)
            {
                foreach (string name in new[] { "Add", "Remove", "AddMaxWorkers", "RemoveAllWorkers",
                    "IncreaseMaxWorkers", "DecreaseMaxWorkers", "OnPriorityPressed" })
                {
                    MethodInfo method = panel.GetMethod(name, Instance);
                    if (method == null) continue;
                    Harmony.Patch(method, new HarmonyMethod(typeof(NetWorkOrders).GetMethod("UiPrefix")), null); count++;
                }
                MethodInfo set = panel.GetMethod("SetWork", Instance);
                if (set != null) Harmony.Patch(set, null, new HarmonyMethod(typeof(NetWorkOrders).GetMethod("PanelPostfix")));
            }
            Type work = ReflectionUtil.FindType("Gameplay.Units.Player.Workers.WorkSystem.WorkBase");
            MethodInfo tired = work == null ? null : work.GetMethod("GetTiredWorkersCount", Instance);
            if (tired != null) Harmony.Patch(tired, null, new HarmonyMethod(typeof(NetWorkOrders).GetMethod("TiredPostfix")));
            return count;
        }
        public static void RemoveAll()
        { Harmony.UnpatchAll(HarmonyId); Reset(); Active = GuestMode = CanSend = null; MySeat = null; Submit = null; Say = null; }
        public static void Reset() { Host.Clear(); Guest.Clear(); Panels.Clear(); _generation = 0; }

        internal static void ClearReplicaWorkers(object work)
        {
            // Replica rosters are presentation data and were never assigned through WorkModule.
            IList workers = GameBridge.Member(work, "_workers") as IList;
            if (workers != null) workers.Clear();
            object working = GameBridge.Member(work, "_workersWorking");
            MethodInfo clear = Method(working, "Clear", 0);
            if (clear != null) clear.Invoke(working, null);
        }

        public static bool UiPrefix(object __instance, MethodBase __originalMethod, object[] __args)
        {
            if (!IsActive()) return true;
            if (__originalMethod.Name == "OnPriorityPressed" && (__args == null || __args.Length < 2 || !Equals(__args[1], true))) return true;
            if (GameplayPersistence.NativeSaveInProgress)
            { Notify("房主正在存档，暂时不能改变世界状态。"); return false; }
            object work = GameBridge.Member(__instance, "_work"), structure = Related(work);
            if (structure == null)
            {
                if (NetAreaWorks.OwnsWork(work)) return NetAreaWorks.WorkforcePrefix(__instance, __originalMethod, __args);
                if (NetVehicleRepairs.TryWorkUi(__instance, __originalMethod, __args)) return false;
                if (!IsGuest()) return true;
                Notify("这项任务尚未同步，请等待房主的任务状态。"); return false;
            }
            string key = Key(structure), mine = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(mine) || NetCoop.OwnerOfStructure(structure) != mine)
            { Notify("只能安排自己建筑的居民。"); return false; }
            if (IsGuest() && (CanSend == null || !CanSend() || Submit == null))
            { Notify("世界尚未同步，劳工安排没有发出。"); return false; }
            string slot = SlotOf(structure, work);
            WorkState state = IsGuest() ? GuestState(key, slot) : Find(Describe(structure), slot);
            if (state == null || state.Type != work.GetType().FullName)
            { Notify("这项工作刚发生变化，请稍候重新打开建筑面板。"); return false; }
            string name = __originalMethod.Name;
            byte kind = name == "Add" ? Add : name == "Remove" ? Remove : name == "AddMaxWorkers" ? Fill
                : name == "RemoveAllWorkers" ? Clear : name == "IncreaseMaxWorkers" ? Increase
                : name == "DecreaseMaxWorkers" ? Decrease : Priority;
            bool shift = Equals(GameBridge.Member(GameBridge.Member(__instance, "_gameKeysController"), "IsShifPressed"), true);
            int amount = shift ? 10 : 1;
            if (kind == Priority)
            { amount = Convert.ToInt32(__args[0]); if (amount > 0 && Equals(GameBridge.Member(__instance, "_isAlarm"), true)) amount += 5; }
            var intent = new Intent { Key = key, Slot = slot, Generation = state.Generation, Kind = kind,
                Amount = amount, All = kind == Priority && shift };
            if (IsGuest()) Submit(intent);
            else
            {
                string keep = NetCoop.CurrentOwner;
                try { NetCoop.Enter(mine); string error = Execute(intent); if (error != null) Notify(error); }
                finally { NetCoop.Enter(keep); }
            }
            return false;
        }

        public static string Execute(Intent intent)
        {
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能改变世界状态。";
            if (IsGuest()) return "劳工安排只能由房主执行";
            if (intent == null || string.IsNullOrEmpty(intent.Key) || intent.Key.Length > 512
                || !KnownSlot(intent.Slot) || intent.Generation <= 0 || intent.Kind < Add || intent.Kind > Priority
                || intent.All && intent.Kind != Priority
                || (intent.Kind == Priority ? intent.Amount < 0 || intent.Amount > 10 : intent.Amount != 1 && intent.Amount != 10))
                return "无效的劳工安排";
            object structure = NetStructureOrders.FindOwnedStructure(intent.Key);
            if (structure == null || NetCoop.OwnerOfStructure(structure) != NetCoop.CurrentOwner) return "建筑不存在或不属于你";
            if (Equals(GameBridge.Member(structure, "IsNpcStructure"), true)
                || !Equals(GameBridge.Member(structure, "IsClaimedByPlayer"), true)
                || GameBridge.IsDemolishedOrRubble(structure)) return "建筑当前不可操作";
            WorkState current = Find(Describe(structure), intent.Slot);
            if (current == null || current.Generation != intent.Generation) return "这项工作已经变化，请重新打开建筑面板";
            object work = GameBridge.Member(structure, intent.Slot);
            if (work == null || Equals(GameBridge.Member(work, "IsDone"), true)) return "这项工作已结束";
            object controller = GameBridge.Resolve("Gameplay.Units.Workers.WorkSystem.WorkController");
            try
            {
                if (intent.Kind == Add || intent.Kind == Fill)
                {
                    int amount = intent.Kind == Fill ? Math.Max(0, current.Maximum-current.People.Count) : intent.Amount;
                    if (amount == 0) return null;
                    InvokeSignal(controller, "AssignWorkers", work, amount, true);
                }
                else if (intent.Kind == Remove || intent.Kind == Clear)
                {
                    if (intent.Kind == Clear) Invoke(work, "RemoveAllWorkers");
                    else for (int i = 0; i < intent.Amount && Count(work) > 0; i++) Invoke(work, "RemoveWorker");
                }
                else if (intent.Kind == Increase || intent.Kind == Decrease)
                {
                    int target = intent.Kind == Decrease ? Math.Max(0, current.Maximum-intent.Amount)
                        : Math.Max(current.Maximum, Math.Min(current.Initial, current.Maximum+intent.Amount));
                    PropertyInfo max = work.GetType().GetProperty("MaxWorkers", Instance);
                    if (max == null || !max.CanWrite) throw new MissingMemberException("MaxWorkers");
                    max.SetValue(work, target, null);
                }
                else
                {
                    MethodInfo method = Method(controller, "OnPriorityChange", 1);
                    if (method == null) throw new MissingMethodException("OnPriorityChange");
                    object signal = Activator.CreateInstance(method.GetParameters()[0].ParameterType, new object[] { work, intent.Amount, intent.All });
                    object[] state;
                    if (NetPopulation.WorkPriorityChangePrefix(controller, signal, out state))
                        try { method.Invoke(controller, new[] { signal }); }
                        finally { NetPopulation.WorkPriorityChangeFinalizer(null, state); }
                }
                NetCoop.MarkDirty(); NetStructureOrders.PublishWorkChanges(structure, intent.All);
                return null;
            }
            catch (Exception e)
            { return "劳工安排未完成：" + (e.InnerException ?? e).Message; }
        }

        internal static List<WorkState> Describe(object structure)
        {
            var result = new List<WorkState>();
            if (!IsActive()) return result;
            string key = Key(structure); if (string.IsNullOrEmpty(key)) return result;
            Dictionary<string, HostWork> records;
            if (!Host.TryGetValue(key, out records)) Host[key] = records = new Dictionary<string, HostWork>(StringComparer.Ordinal);
            var seen = new HashSet<object>(); var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (string slot in Slots)
            {
                object work = GameBridge.Member(structure, slot);
                if (work == null || Equals(GameBridge.Member(work, "IsDone"), true) || !seen.Add(work)) continue;
                IEnumerable people = GameBridge.Member(work, "Workers") as IEnumerable;
                if (people == null) continue;
                present.Add(slot); HostWork record;
                if (!records.TryGetValue(slot, out record) || !ReferenceEquals(record.Native.Target, work))
                {
                    if (_generation == int.MaxValue) throw new InvalidOperationException("Native work generation exhausted");
                    records[slot] = record = new HostWork { Native = new WeakReference(work), Generation = ++_generation };
                }
                var state = new WorkState { Slot = slot, Type = work.GetType().FullName, Generation = record.Generation,
                    Maximum = Number(work, "MaxWorkers"), Initial = Number(work, "InitialMaxWorkers"),
                    Priority = Number(work, "Priority"), Tired = Convert.ToInt32(Invoke(work, "GetTiredWorkersCount")) };
                foreach (object person in people)
                { string id = GameBridge.Member(person, "Id") as string; if (!string.IsNullOrEmpty(id)) state.People.Add(id); }
                result.Add(state);
            }
            var retired = new List<string>(); foreach (string slot in records.Keys) if (!present.Contains(slot)) retired.Add(slot);
            foreach (string slot in retired) records.Remove(slot);
            return result;
        }
        internal static bool Changed(List<WorkState> a, List<WorkState> b)
        {
            if (a == null || b == null) return a != b;
            if (a.Count != b.Count) return true;
            for (int i = 0; i < a.Count; i++)
            {
                WorkState x = a[i], y = b[i];
                if (x.Slot != y.Slot || x.Type != y.Type || x.Generation != y.Generation || x.Maximum != y.Maximum
                    || x.Initial != y.Initial || x.Priority != y.Priority || x.Tired != y.Tired || x.People.Count != y.People.Count) return true;
                for (int p = 0; p < x.People.Count; p++) if (x.People[p] != y.People[p]) return true;
            }
            return false;
        }
        internal static IEnumerable<bool> DescribeSteps(object structure, Action<List<WorkState>> completed)
        {
            var result = new List<WorkState>(); string key = Key(structure);
            if (!IsActive() || string.IsNullOrEmpty(key)) { completed(result); yield break; }
            Dictionary<string, HostWork> records;
            if (!Host.TryGetValue(key, out records)) Host[key] = records = new Dictionary<string, HostWork>(StringComparer.Ordinal);
            var seen = new HashSet<object>(); var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (string slot in Slots)
            {
                object work = GameBridge.Member(structure, slot);
                if (work == null || Equals(GameBridge.Member(work, "IsDone"), true) || !seen.Add(work)) continue;
                IEnumerable people = GameBridge.Member(work, "Workers") as IEnumerable; if (people == null) continue;
                present.Add(slot); HostWork record;
                if (!records.TryGetValue(slot, out record) || !ReferenceEquals(record.Native.Target, work))
                {
                    if (_generation == int.MaxValue) throw new InvalidOperationException("Native work generation exhausted");
                    records[slot] = record = new HostWork { Native = new WeakReference(work), Generation = ++_generation };
                }
                var state = new WorkState { Slot = slot, Type = work.GetType().FullName, Generation = record.Generation,
                    Maximum = Number(work, "MaxWorkers"), Initial = Number(work, "InitialMaxWorkers"),
                    Priority = Number(work, "Priority"), Tired = Convert.ToInt32(Invoke(work, "GetTiredWorkersCount")) };
                // Snapshot references before yielding: native assignments may change
                // between Unity frames, while these residents' stable IDs do not.
                var snapshot = new List<object>(); foreach (object person in people) snapshot.Add(person);
                int slice = 0;
                foreach (object person in snapshot)
                {
                    string id = GameBridge.Member(person, "Id") as string;
                    if (!string.IsNullOrEmpty(id)) state.People.Add(id);
                    if (++slice == 128) { slice = 0; yield return true; }
                }
                result.Add(state);
            }
            var retired = new List<string>(); foreach (string slot in records.Keys) if (!present.Contains(slot)) retired.Add(slot);
            foreach (string slot in retired) records.Remove(slot); completed(result);
        }
        internal static IEnumerable<bool> WriteStatesSteps(NetWriter writer, List<WorkState> states)
        {
            writer.U8((byte)(states == null ? 0 : states.Count)); if (states == null) yield break;
            foreach (WorkState state in states)
            {
                if (state.People.Count > MaxWorkers) throw new InvalidOperationException("Native workforce exceeds the supported resident limit");
                writer.Text(state.Slot).Text(state.Type).I32(state.Generation).I32(state.Maximum).I32(state.Initial)
                    .U8((byte)state.Priority).U16((ushort)state.Tired).U16((ushort)state.People.Count);
                int slice = 0; foreach (string id in state.People)
                { writer.Text(id); if (++slice == 128) { slice = 0; yield return true; } }
            }
        }
        internal static void WriteStates(NetWriter writer, List<WorkState> states)
        {
            if (states == null) states = new List<WorkState>();
            writer.U8((byte)states.Count);
            foreach (WorkState state in states)
            {
                if (state.People.Count > MaxWorkers) throw new InvalidOperationException("Native workforce exceeds the supported resident limit");
                writer.Text(state.Slot).Text(state.Type).I32(state.Generation).I32(state.Maximum).I32(state.Initial)
                    .U8((byte)state.Priority).U16((ushort)state.Tired).U16((ushort)state.People.Count);
                foreach (string id in state.People) writer.Text(id);
            }
        }
        internal static List<WorkState> ReadStates(NetReader reader)
        {
            int count = reader.U8(); if (count > Slots.Length) throw new InvalidOperationException("Too many native works");
            var result = new List<WorkState>(); var slots = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                var state = new WorkState { Slot = reader.Text(), Type = reader.Text(), Generation = reader.I32(),
                    Maximum = reader.I32(), Initial = reader.I32(), Priority = reader.U8(), Tired = reader.U16() };
                int people = reader.U16();
                if (!KnownSlot(state.Slot) || !slots.Add(state.Slot) || string.IsNullOrEmpty(state.Type) || state.Type.Length > 512
                    || state.Generation <= 0 || state.Maximum < 0 || state.Maximum > MaxWorkers || state.Initial < 0
                    || state.Initial > MaxWorkers || state.Priority > 10 || people > MaxWorkers || state.Tired > people)
                    throw new InvalidOperationException("Invalid native workforce");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (int p = 0; p < people; p++)
                { string id = reader.Text(); if (string.IsNullOrEmpty(id) || id.Length > 256 || !ids.Add(id)) throw new InvalidOperationException("Invalid workforce resident"); state.People.Add(id); }
                result.Add(state);
            }
            return result;
        }
        internal static bool Apply(object structure, List<WorkState> states)
        {
            if (!IsActive() || !IsGuest() || states == null) return true;
            string key = Key(structure); if (string.IsNullOrEmpty(key)) return false;
            Guest[key] = states; bool complete = true;
            foreach (WorkState state in states)
            {
                object work = GameBridge.Member(structure, state.Slot);
                if (work == null || work.GetType().FullName != state.Type) { complete = false; continue; }
                IList workers = GameBridge.Member(work, "_workers") as IList;
                if (workers == null) { complete = false; continue; }
                var people = new List<object>();
                foreach (string id in state.People)
                { object person = NetUnits.Find(id); if (!GameBridge.Alive(person)) complete = false; else people.Add(person); }
                // Native setters assign/unassign workers and can charge resources. Only
                // mirror backing fields; native UI refresh reads this authoritative view.
                Field(work, "_maxWorkers").SetValue(work, state.Maximum);
                Field(work, "_initialMaxWorkers").SetValue(work, state.Initial);
                Field(work, "_priority").SetValue(work, state.Priority);
                workers.Clear(); foreach (object person in people) workers.Add(person);
                state.Native = new WeakReference(work);
            }
            RefreshPanels(); return complete;
        }
        public static void PanelPostfix(object __instance)
        {
            if (!IsActive() || !IsGuest() || __instance == null) return;
            bool tracked = false;
            for (int i = Panels.Count-1; i >= 0; i--)
            { object panel = Panels[i].Target; if (!GameBridge.Alive(panel)) Panels.RemoveAt(i); else if (ReferenceEquals(panel, __instance)) tracked = true; }
            if (!tracked) { if (Panels.Count >= 64) Panels.RemoveAt(0); Panels.Add(new WeakReference(__instance)); }
            object work = GameBridge.Member(__instance, "_work"), structure = Related(work);
            List<WorkState> states; string key = Key(structure);
            if (key != null && Guest.TryGetValue(key, out states)) Apply(structure, states);
        }
        public static void TiredPostfix(object __instance, ref int __result)
        {
            if (!IsActive() || !IsGuest()) return;
            object structure = Related(__instance); WorkState state = GuestState(Key(structure), SlotOf(structure, __instance));
            if (state != null && state.Native != null && ReferenceEquals(state.Native.Target, __instance)) __result = state.Tired;
        }
        private static void RefreshPanels()
        {
            for (int i = Panels.Count-1; i >= 0; i--)
            { object panel = Panels[i].Target; if (!GameBridge.Alive(panel)) Panels.RemoveAt(i); else if (GameBridge.Member(panel, "_work") != null) Invoke(panel, "UpdateWorkersCounter"); }
        }
        internal static void Prune(IDictionary<string, object> structures)
        {
            var retired = new List<string>();
            foreach (string key in Host.Keys) if (!structures.ContainsKey(key)) retired.Add(key);
            foreach (string key in retired) Host.Remove(key);
            retired.Clear(); foreach (string key in Guest.Keys) if (!structures.ContainsKey(key)) retired.Add(key);
            foreach (string key in retired) Guest.Remove(key);
        }
        internal static void ForgetStructure(string key)
        { Host.Remove(key); Guest.Remove(key); }
        private static WorkState GuestState(string key, string slot)
        { List<WorkState> states; return key != null && slot != null && Guest.TryGetValue(key, out states) ? Find(states, slot) : null; }
        private static WorkState Find(List<WorkState> states, string slot)
        { if (states != null) foreach (WorkState state in states) if (state.Slot == slot) return state; return null; }
        private static bool KnownSlot(string slot) { return Array.IndexOf(Slots, slot) >= 0; }
        private static string SlotOf(object structure, object work)
        { if (structure != null && work != null) foreach (string slot in Slots) if (ReferenceEquals(GameBridge.Member(structure, slot), work)) return slot; return null; }
        private static object Related(object work)
        { MethodInfo method = Method(work, "GetRelatedStructure", 0); return method == null ? null : method.Invoke(work, null); }
        private static string Key(object structure)
        { MethodInfo method = Method(structure, "GetId", 0); return method == null ? null : method.Invoke(structure, null) as string; }
        private static int Number(object target, string name) { return Convert.ToInt32(GameBridge.Member(target, name) ?? 0); }
        private static int Count(object work) { ICollection list = GameBridge.Member(work, "Workers") as ICollection; return list == null ? 0 : list.Count; }
        private static MethodInfo Method(object target, string name, int count)
        { if (target != null) foreach (MethodInfo method in target.GetType().GetMethods(Instance)) if (method.Name == name && method.GetParameters().Length == count) return method; return null; }
        private static object Invoke(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); if (method == null) throw new MissingMethodException(name); return method.Invoke(target, args); }
        private static void InvokeSignal(object controller, string name, object work, int amount, bool flag)
        {
            MethodInfo method = Method(controller, name, 1); if (method == null) throw new MissingMethodException(name);
            object signal = Activator.CreateInstance(method.GetParameters()[0].ParameterType, new object[] { work, amount, flag });
            method.Invoke(controller, new[] { signal });
        }
        private static FieldInfo Field(object target, string name)
        {
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            { FieldInfo field = type.GetField(name, Instance | BindingFlags.DeclaredOnly); if (field != null) return field; }
            throw new MissingFieldException(name);
        }
    }
}
