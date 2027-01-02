using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>Native construction remains native work; guests send cancellation intentions and render the host's work.</summary>
    public static class NetConstructionOrders
    {
        public const byte CommandKind = 30, StateMessage = 32, Cancel = 1;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.construction-orders";
        private const int MaximumStates = 16384, MaximumResources = 256, BatchSize = 24;
        private const int MaximumPacketBytes = NetLink.MaxFrameBytes - 1;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<string, Record> Records = new Dictionary<string, Record>(StringComparer.Ordinal);
        private static readonly Dictionary<string, State> Pending = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> Applied = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, State> Displays = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly HashSet<string> BaselineSeen = new HashSet<string>(StringComparer.Ordinal);
        private static int _generation, _revision, _mirror, _cursor, _pendingCursor;
        private static float _nextSample;
        private static bool _inBaseline, _visionBaseline;
        public static Func<bool> Active, GuestMode, CanSend;
        public static Func<string> MySeat;
        public static Func<List<object>> Snapshot;
        public static Action<Intent> Submit;
        public static Action<NetMessage> Publish;
        public static Action<string> Say;

        public sealed class Intent
        {
            public string Key = "", Slot = "";
            public int Generation;
        }
        private sealed class Record
        {
            public WeakReference Structure, Work;
            public int Generation;
            public State State;
            public byte[] Signature, Published;
        }
        private sealed class Crate { public string Resource; public float Quantity, Maximum; }
        private sealed class Scavenge
        {
            public float Total, Left, Worked, Discover, OneDiscover;
            public readonly List<Crate> Crates = new List<Crate>();
        }
        internal sealed class Container
        {
            public int Capacity;
            public readonly Dictionary<string, float> Resources = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Locked = new Dictionary<string, int>(StringComparer.Ordinal);
        }
        private sealed class RefundScope
        {
            private readonly object _container;
            private readonly IDictionary _ledger;
            private readonly FieldInfo _added, _updated;
            private readonly Delegate _originalAdded, _originalUpdated;
            private readonly Dictionary<string, int> _used = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _credited = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly List<KeyValuePair<FieldInfo, object[]>> _notifications = new List<KeyValuePair<FieldInfo, object[]>>();
            internal RefundScope(object container, object work)
            {
                _container = container; _ledger = GameBridge.Member(work, "UsedResources") as IDictionary;
                if (_ledger == null || container == null) throw new MissingMemberException("construction refund ledger or container");
                ReadLedger(work, "UsedResources", _used);
                _added = Field(container, "OnResourceAdded"); _updated = Field(container, "OnResourcesUpdated");
                if (_added == null || _updated == null) throw new MissingMemberException("construction resource notifications");
                MethodInfo addedInvoke = _added.FieldType.GetMethod("Invoke");
                ParameterInfo[] parameters = addedInvoke == null ? new ParameterInfo[0] : addedInvoke.GetParameters();
                if (parameters.Length != 4 || parameters[2].ParameterType != typeof(float) || _updated.FieldType != typeof(Action))
                    throw new MissingMemberException("construction resource notification signature");
                MethodInfo capture = typeof(RefundScope).GetMethod("Added", Instance).MakeGenericMethod(parameters[0].ParameterType, parameters[1].ParameterType, parameters[3].ParameterType);
                Delegate added = Delegate.CreateDelegate(_added.FieldType, this, capture);
                _originalAdded = _added.GetValue(container) as Delegate; _originalUpdated = _updated.GetValue(container) as Delegate;
                try { _added.SetValue(container, added); _updated.SetValue(container, (Action)Updated); }
                catch { Restore(); throw; }
            }
            private void Added<TContainer, TResource, TReason>(TContainer container, TResource resource, float amount, TReason reason)
            {
                // The native added event follows both quantity and capacity writes.
                // Capture it without running observers inside DeleteWork's foreach.
                string key = resource.ToString(); int used, credited;
                if (_used.TryGetValue(key, out used) && Finite(amount) && amount > 0f)
                { _credited.TryGetValue(key, out credited); _credited[key] = (int)Math.Min(used, credited + (double)amount); }
                _notifications.Add(new KeyValuePair<FieldInfo, object[]>(_added, new object[] { container, resource, amount, reason }));
            }
            private void Updated()
            { _notifications.Add(new KeyValuePair<FieldInfo, object[]>(_updated, new object[0])); }
            internal void Settle()
            {
                // Native success already cleared the ledger. On interruption only
                // the resources whose native write reached Added have been refunded.
                var keys = new List<object>(); foreach (object key in _ledger.Keys) keys.Add(key);
                foreach (object key in keys)
                {
                    int credited, used; string name = key.ToString();
                    if (!_credited.TryGetValue(name, out credited) || !_used.TryGetValue(name, out used)) continue;
                    int left = Math.Max(0, used - credited); if (left == 0) _ledger.Remove(key); else _ledger[key] = left;
                }
            }
            internal void Restore()
            { _added.SetValue(_container, _originalAdded); _updated.SetValue(_container, _originalUpdated); }
            internal void Publish()
            {
                foreach (var notification in _notifications)
                {
                    // An added listener may replace the following updated listeners.
                    Delegate listeners = notification.Key.GetValue(_container) as Delegate; if (listeners == null) continue;
                    foreach (Delegate listener in listeners.GetInvocationList())
                        try { listener.DynamicInvoke(notification.Value); }
                        catch (Exception error) { ModPackLog.Warn("construction notification failed after committed refund: " + Detail(error)); }
                }
            }
        }
        private sealed class State
        {
            public string Key, Owner, Draft, Phase, Slot;
            public int Generation, Revision;
            public bool City, Horizontal;
            public float Progress, Partial, Target, Length, Rotation, Hp, MaxHp, StartPartial, StartHealth;
            public readonly Dictionary<string, int> Cost = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Total = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Used = new Dictionary<string, int>(StringComparer.Ordinal);
            public Container Materials; public Scavenge Loot;
            public List<NetWorkOrders.WorkState> Workforce;
        }
        private static bool Enabled() { return Active != null && Active(); }
        private static bool Guest() { return GuestMode != null && GuestMode(); }
        private static bool Flag(object value, string name) { return Equals(GameBridge.Member(value, name), true); }
        private static float Number(object value, string name) { return Convert.ToSingle(GameBridge.Member(value, name) ?? 0f); }
        private static string Text(object value, string name) { return GameBridge.Member(value, name) as string; }
        private static void Notice(string message) { if (Say != null) Say(message); }
        private static bool Running(string phase) { return phase == "Constructing" || phase == "ExtraAdapting"; }
        private static string Key(object value) { return InvokeOptional(value, "GetId") as string; }
        private static string Phase(object value)
        { object state = GameBridge.Member(GameBridge.Member(GameBridge.Member(value, "StateMachine"), "CurrentState"), "StateType"); return state == null ? "" : state.ToString(); }
        private static string Slot(object value) { return Phase(value) == "ExtraAdapting" ? "ExtraAdaptationWork" : "BuildWork"; }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId); int count = 0;
            count += Hook("UI.InfoPanels.StructureInProgressPanelInfo", "OnCancelButtonClicked", "CancelFromPanel");
            count += Hook("UI.InfoPanels.WorksPanels.SplitWorkPanel", "OnCancelButtonClicked", "CancelFromPanel");
            count += Hook("Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "CancelWork", "CancelWorkPrefix");
            count += Hook("Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "DeleteWork", "DeleteWorkPrefix");
            count += Hook("Gameplay.Units.Workers.WorkSystem.Works.ExtraAdaptationWork", "DeleteWork", "DeleteWorkPrefix");
            // Structure.DropResources is abstract; patch both native implementations.
            count += Hook("Gameplay.Rebuilding.PlaceableStructure", "DropResources", "SimulationPrefix");
            count += Hook("Gameplay.Buildings.Building", "DropResources", "SimulationPrefix");
            count += Hook("Gameplay.Scavenge.ScavengeWork", "Execute", "SimulationPrefix");
            count += Hook("Gameplay.Buildings.Building", "InitializeScavengeWorkAndGenerateResources", "ScavengeCreationPrefix");
            foreach (string typeName in new[] { "Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "Gameplay.Units.Workers.WorkSystem.Works.BuildStructureWork" })
            {
                Type type = ReflectionUtil.FindType(typeName); MethodInfo execute = type == null ? null : type.GetMethod("Execute", Instance | BindingFlags.DeclaredOnly);
                if (execute == null) continue;
                Harmony.Patch(execute, new HarmonyMethod(typeof(NetConstructionOrders).GetMethod("ExecutePrefix").MakeGenericMethod(execute.ReturnType)), null); count++;
            }
            foreach (string panel in new[] { "UI.InfoPanels.StructureInProgressPanelInfo", "UI.InfoPanels.WorksPanels.SplitWorkPanel" })
                count += Hook(panel, "UpdateCostProgress", "CostPresentationPrefix");
            return count;
        }
        private static int Hook(string name, string method, string prefix)
        {
            Type type = ReflectionUtil.FindType(name); MethodInfo native = type == null ? null : type.GetMethod(method, Instance);
            if (native == null) return 0; Harmony.Patch(native, new HarmonyMethod(typeof(NetConstructionOrders).GetMethod(prefix)), null); return 1;
        }
        public static void RemoveAll()
        { Harmony.UnpatchAll(HarmonyId); Reset(); Active = GuestMode = CanSend = null; MySeat = null; Snapshot = null; Submit = null; Publish = null; Say = null; }
        public static void Reset()
        { Records.Clear(); Pending.Clear(); Applied.Clear(); Displays.Clear(); BaselineSeen.Clear(); _generation = _revision = _mirror = _cursor = _pendingCursor = 0; _nextSample = 0f; _inBaseline = _visionBaseline = false; }
        public static int PendingCount() { return Pending.Count; }
        public static bool SimulationPrefix() { return !Enabled() || !Guest(); }
        public static bool ExecutePrefix<T>(ref T __result)
        { if (SimulationPrefix()) return true; __result = (T)Enum.Parse(typeof(T), "InProgress"); return false; }
        public static void DeleteWorkPrefix(object __instance)
        {
            if (!Enabled() || !Guest() || !ConstructionWork(GameBridge.Member(__instance, "Structure"), __instance)) return;
            PrepareMirrorRetirement(__instance);
        }
        public static bool ScavengeCreationPrefix(object __instance)
        {
            if (!Enabled() || !Guest()) return true;
            if (CreateScavengeWork(__instance) == null)
                throw new MissingMethodException("InitializeScavengeWork");
            return false;
        }
        public static bool CancelFromPanel(object __instance)
        {
            if (!Enabled() || _mirror > 0) return true;
            object work = GameBridge.Member(__instance, "_displayedWork");
            object structure = GameBridge.Member(work, "Structure") ?? GameBridge.Member(__instance, "Structure");
            if (!ConstructionWork(structure, work)) return true;
            return Route(structure, work, __instance);
        }
        public static bool CancelWorkPrefix(object __instance)
        {
            if (!Enabled() || _mirror > 0 || !Guest()) return true;
            object structure = GameBridge.Member(__instance, "Structure");
            return !ConstructionWork(structure, __instance) || Route(structure, __instance, null);
        }
        private static bool ConstructionWork(object structure, object work)
        { return work != null && (ReferenceEquals(work, GameBridge.Member(structure, "BuildWork")) || ReferenceEquals(work, GameBridge.Member(structure, "ExtraAdaptationWork"))); }
        private static bool Route(object structure, object work, object panel)
        {
            string key = Key(structure), mine = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(key) || work == null) { Notice("这项施工尚未同步，请稍后重试。"); return false; }
            if (string.IsNullOrEmpty(mine) || NetCoop.OwnerOfStructure(structure) != mine)
            { Notice("只能取消自己建筑的施工。"); return false; }
            Record record;
            if (!Guest()) Capture(structure);
            if (!Records.TryGetValue(key, out record) || record.Work == null || !ReferenceEquals(record.Work.Target, work)
                || record.State == null || !Running(record.State.Phase))
            { Notice("施工任务已经变化，请重新打开建筑面板。"); return false; }
            var intent = new Intent { Key = key, Generation = record.Generation, Slot = record.State.Slot };
            if (Guest())
            {
                if (CanSend == null || !CanSend() || Submit == null) Notice("世界尚未同步，取消施工没有发出。");
                else { Submit(intent); Notice("取消施工已发给房主，正在确认。"); }
            }
            else
            {
                string keep = NetCoop.CurrentOwner;
                try { NetCoop.Enter(mine); string error = Execute(intent); if (error != null) Notice(error); else InvokeOptional(panel, "ClosePanel"); }
                finally { NetCoop.Enter(keep); }
            }
            return false;
        }
        public static NetMessage Encode(Intent intent, ushort command)
        { return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(CommandKind).Text(intent.Key).Text(intent.Slot).I32(intent.Generation).Build()); }
        public static string ExecutePayload(byte[] payload)
        {
            var reader = new NetReader(payload); reader.U16(); if (reader.U8() != CommandKind) return "无效的施工取消命令";
            var intent = new Intent { Key = reader.Text(), Slot = reader.Text(), Generation = reader.I32() };
            if (reader.HasMore()) return "施工取消命令含有多余数据"; return Execute(intent);
        }
        public static string Execute(Intent intent)
        {
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能改变世界状态。";
            if (Guest()) return "施工取消只能由房主执行";
            if (intent == null || string.IsNullOrEmpty(intent.Key) || intent.Key.Length > 512 || intent.Generation <= 0
                || intent.Slot != "BuildWork" && intent.Slot != "ExtraAdaptationWork") return "无效的施工取消命令";
            object structure = Find(intent.Key);
            if (!GameBridge.Alive(structure) || Flag(structure, "IsNpcStructure")
                || NetCoop.OwnerOfStructure(structure) != NetCoop.CurrentOwner) return "建筑不存在或不属于你";
            State state = Capture(structure); Record record;
            if (state == null || !Running(state.Phase) || state.Slot != intent.Slot || state.Generation != intent.Generation
                || !Records.TryGetValue(intent.Key, out record)) return "施工任务已经变化，请重新打开建筑面板";
            object work = GameBridge.Member(structure, intent.Slot);
            if (work == null || !ReferenceEquals(work, record.Work.Target) || !ReferenceEquals(work, GameBridge.Member(structure, "CurrentWork"))
                || Flag(work, "IsDone")) return "这项施工已结束";
            RefundScope refunds = null; Exception failed = null;
            try
            {
                refunds = new RefundScope(GameBridge.Member(structure, intent.Slot == "ExtraAdaptationWork" ? "ResourcesContainer" : "DropResourcesContainer"), work);
                Invoke(work, "CancelWork");
            }
            catch (Exception error) { failed = error; }
            finally
            {
                if (refunds != null) try { refunds.Settle(); } finally { refunds.Restore(); }
            }
            // MainResourcesContainer has now completed its derived bookkeeping and
            // the source work ledger is committed before any observer can save.
            if (refunds != null) refunds.Publish();
            if (failed != null)
            {
                if (!Running(Phase(structure)) || !ReferenceEquals(work, GameBridge.Member(structure, "CurrentWork")))
                { PublishState(Capture(structure)); NetCoop.MarkDirty(); ModPackLog.Warn("construction cancelled; native tail callback failed: " + Detail(failed)); return null; }
                return "取消施工未完成：" + Detail(failed);
            }
            PublishState(Capture(structure)); NetCoop.MarkDirty(); return null;
        }

        private static State Capture(object structure)
        {
            if (!GameBridge.Alive(structure) || Flag(structure, "IsNpcStructure")) return null;
            string key = Key(structure), phase = Phase(structure);
            if (string.IsNullOrEmpty(key)) return null; Record record;
            bool known = Records.TryGetValue(key, out record);
            if (!Running(phase) && !known) return null;
            if (phase != "Constructing" && phase != "ExtraAdapting" && phase != "Abandoned" && phase != "Completed" && phase != "Empty") return null;
            string owner = NetCoop.OwnerOfStructure(structure);
            if (owner == null && known && record.State != null) owner = record.State.Owner;
            if (owner == null && Running(phase))
            { owner = NetBases.HostSeat ?? "p0"; if (!NetCoop.BindStructure(structure, owner)) return null; }
            if (owner == null) return null;
            object work = Running(phase) ? GameBridge.Member(structure, Slot(structure)) : null;
            if (work == null && Running(phase)) return null;
            if (!known)
            {
                if (Records.Count >= MaximumStates) throw new InvalidOperationException("施工同步记录已满");
                Records[key] = record = new Record { Structure = new WeakReference(structure) };
            }
            if (work != null && (record.Work == null || !ReferenceEquals(record.Work.Target, work)))
            { if (_generation == int.MaxValue) throw new InvalidOperationException("施工任务编号已耗尽"); record.Generation = ++_generation; record.Work = new WeakReference(work); }
            var state = new State { Key = key, Owner = owner, Draft = Text(GameBridge.Member(structure, "Draft"), "Id") ?? "",
                Phase = phase, Slot = Running(phase) ? Slot(structure) : "", Generation = record.Generation,
                City = GameBridge.Member(structure, "PartialBuildingHandler") != null, Progress = Number(work, "Progress"),
                StartPartial = Number(work, "StartPartialValue"), StartHealth = Number(work, "StartHealthDiff"),
                Hp = Number(GameBridge.Member(structure, "Health"), "Hp"), MaxHp = Number(GameBridge.Member(structure, "Health"), "MaxHp") };
            object partial = GameBridge.Member(structure, "PartialBuildingHandler");
            state.Partial = partial == null ? 1f : Number(partial, "CurrentPartialValue"); state.Target = partial == null ? 1f : Number(partial, "TargetValue");
            state.Length = Number(partial, "Lenght"); state.Rotation = Number(partial, "Rotation");
            object style = GameBridge.Member(partial, "AdaptationStyle"); state.Horizontal = style != null && style.ToString() == "Horizontal";
            ReadLedger(work, "Cost", state.Cost); ReadLedger(work, "TotalCost", state.Total); ReadLedger(work, "UsedResources", state.Used);
            state.Materials = CaptureContainer(GameBridge.Member(structure, "ResourcesContainer"));
            object loot = GameBridge.Member(structure, "ScavengeWork");
            if (loot != null)
            {
                state.Loot = new Scavenge { Total = Number(loot, "TimeToScavenge"), Left = Number(loot, "TimeLeftToScavenge"),
                    Worked = Number(loot, "_timeScavenged") };
                IEnumerable crates = GameBridge.Member(loot, "ResourcesToFind") as IEnumerable;
                int count = 0;
                if (crates != null) foreach (object crate in crates)
                {
                    state.Loot.Crates.Add(new Crate { Resource = GameBridge.Member(crate, "ResourceID").ToString(), Quantity = Number(crate, "Quantity"), Maximum = Number(crate, "MaxQuantity") });
                    count++;
                }
                // The native ScavengeWork calculates 1 / ResourcesToFind.Count.
                // An already-empty list therefore leaves both discovery timers at
                // PositiveInfinity even though no discovery can happen again.
                state.Loot.Discover = count == 0 ? 0f : Number(loot, "_discoverTime");
                state.Loot.OneDiscover = count == 0 ? 0f : Number(loot, "_oneDiscoverTime");
            }
            state.Workforce = NetWorkOrders.Describe(structure);
            byte[] signature = EncodeBody(state, false);
            if (!Equal(record.Signature, signature))
            { if (_revision == int.MaxValue) throw new InvalidOperationException("施工状态编号已耗尽"); state.Revision = ++_revision; record.Signature = signature; }
            else state.Revision = record.State.Revision;
            record.State = state; record.Structure = new WeakReference(structure); return state;
        }
        internal static Container CaptureContainer(object container)
        {
            if (container == null) return null;
            var result = new Container { Capacity = Convert.ToInt32(GameBridge.Member(container, "Capacity") ?? 0) };
            IDictionary resources = GameBridge.Member(container, "Resources") as IDictionary;
            if (resources != null) foreach (DictionaryEntry item in resources) if (Convert.ToSingle(item.Value) != 0f) result.Resources.Add(item.Key.ToString(), Convert.ToSingle(item.Value));
            IDictionary locked = GameBridge.Member(container, "LockedResources") as IDictionary;
            if (locked != null) foreach (DictionaryEntry item in locked) if (Convert.ToInt32(item.Value) != 0) result.Locked.Add(item.Key.ToString(), Convert.ToInt32(item.Value));
            return result;
        }
        private static void ReadLedger(object target, string member, Dictionary<string, int> ledger)
        { IDictionary values = GameBridge.Member(target, member) as IDictionary; if (values != null) foreach (DictionaryEntry item in values) ledger.Add(item.Key.ToString(), Convert.ToInt32(item.Value)); }
        private static void PublishState(State state)
        {
            if (state == null || Publish == null) return; Record record = Records[state.Key];
            byte[] body = EncodeBody(state, true); Publish(Packet(new[] { body })); record.Published = record.Signature;
            if (!Running(state.Phase)) Records.Remove(state.Key);
        }
        public static void Tick()
        {
            if (!Enabled()) return; if (Guest()) { ApplyPending(); return; }
            float now = UnityEngine.Time.unscaledTime; if (now < _nextSample) return; _nextSample = now + .25f;
            PruneDeadRecords();
            List<object> structures = Structures(true); if (structures.Count == 0) return; int budget = Math.Min(128, structures.Count);
            while (budget-- > 0)
            { if (_cursor >= structures.Count) _cursor = 0; State state = Capture(structures[_cursor++]);
              if (state != null && !Equal(Records[state.Key].Published, Records[state.Key].Signature)) PublishState(state); }
        }
        public static IEnumerable<NetMessage> BaselineStream()
        {
            if (!Enabled() || Guest()) yield break;
            PruneDeadRecords();
            yield return new NetMessage(StateMessage, new NetWriter().U8(0).Build());
            int visited = 0, bytes = 2; var bodies = new List<byte[]>(); var retired = new List<string>();
            foreach (object structure in Structures())
            {
                State state = Capture(structure);
                if (state != null)
                {
                    byte[] body = EncodeBody(state, true);
                    if (body.Length > MaximumPacketBytes - 2) throw new InvalidOperationException("单项施工状态超过网络帧上限");
                    if (bodies.Count > 0 && (bodies.Count == BatchSize || bytes + (long)body.Length > MaximumPacketBytes))
                    { yield return Packet(bodies); bodies.Clear(); bytes = 2; }
                    bodies.Add(body); bytes += body.Length; if (!Running(state.Phase)) retired.Add(state.Key);
                }
                if (++visited == 128) { visited = 0; yield return null; }
            }
            if (bodies.Count > 0) yield return Packet(bodies);
            yield return new NetMessage(StateMessage, new NetWriter().U8(2).Build());
            foreach (string key in retired) Records.Remove(key);
        }
        private static NetMessage Packet(IEnumerable<byte[]> bodies)
        { var list = new List<byte[]>(bodies); long bytes = 2; foreach (byte[] body in list) bytes += body.Length; if (list.Count == 0 || list.Count > BatchSize || bytes > MaximumPacketBytes) throw new InvalidOperationException("施工状态超过网络帧上限"); using (var stream = new MemoryStream()) { stream.WriteByte(1); stream.WriteByte((byte)list.Count); foreach (byte[] body in list) stream.Write(body, 0, body.Length); return new NetMessage(StateMessage, stream.ToArray()); } }
        private static byte[] EncodeBody(State state, bool revision)
        {
            var writer = new NetWriter().Text(state.Key).Text(state.Owner).Text(state.Draft).Text(state.Phase).Text(state.Slot)
                .I32(state.Generation).I32(revision ? state.Revision : 0).Bool(state.City).Bool(state.Horizontal)
                .F32(state.Progress).F32(state.Partial).F32(state.Target).F32(state.Length).F32(state.Rotation).F32(state.Hp).F32(state.MaxHp).F32(state.StartPartial).F32(state.StartHealth);
            WriteLedger(writer, state.Cost); WriteLedger(writer, state.Total); WriteLedger(writer, state.Used);
            WriteContainer(writer, state.Materials);
            writer.Bool(state.Loot != null); if (state.Loot != null)
            {
                writer.F32(state.Loot.Total).F32(state.Loot.Left).F32(state.Loot.Worked).F32(state.Loot.Discover).F32(state.Loot.OneDiscover).U16((ushort)state.Loot.Crates.Count);
                foreach (Crate crate in state.Loot.Crates) writer.Text(crate.Resource).F32(crate.Quantity).F32(crate.Maximum);
            }
            NetWorkOrders.WriteStates(writer, state.Workforce); return writer.Build();
        }
        private static void WriteLedger(NetWriter writer, Dictionary<string, int> ledger)
        { writer.U16((ushort)ledger.Count); foreach (var item in ledger) writer.Text(item.Key).I32(item.Value); }
        internal static NetMessage FilterVision(NetMessage message, Func<NetAssetVision.Entry, bool> include)
        {
            if (message == null || message.Type != StateMessage) return message;
            if (message.Payload == null || message.Payload.Length == 0 || message.Payload.Length > MaximumPacketBytes) throw new InvalidOperationException("施工状态消息长度无效");
            var reader = new NetReader(message.Payload); byte kind = reader.U8();
            if (kind == 0 || kind == 2) return message;
            if (kind != 1) throw new InvalidOperationException("施工状态消息种类无效");
            int count = reader.U8(); if (count == 0 || count > BatchSize) throw new InvalidOperationException("施工状态数量无效");
            var states = new List<State>(); var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            { State state = ReadState(reader); if (!keys.Add(state.Key)) throw new InvalidOperationException("施工状态编号重复"); states.Add(state); }
            if (reader.HasMore()) throw new InvalidOperationException("施工状态不完整或包含多余数据");
            var bodies = new List<byte[]>();
            foreach (State state in states)
            {
                byte[] body = EncodeBody(state, true); NetMessage single = count == 1 ? message : Packet(new[] { body });
                if (include(new NetAssetVision.Entry { Channel = StateMessage, Key = state.Key, Owner = state.Owner,
                    Generation = state.Generation, Revision = state.Revision, Terminal = !Running(state.Phase), Message = single })) bodies.Add(body);
            }
            return bodies.Count == 0 ? null : bodies.Count == count ? message : Packet(bodies);
        }
        internal static bool VisionExists(string key)
        {
            Record record;
            return key != null && Records.TryGetValue(key, out record) && record.Structure != null
                && GameBridge.Alive(record.Structure.Target) && record.State != null && Running(record.State.Phase);
        }
        internal static void HideForVision(string key)
        {
            if (!Guest() || string.IsNullOrEmpty(key)) return;
            Record record; object structure = Records.TryGetValue(key, out record) && record.Structure != null ? record.Structure.Target : null;
            if (!GameBridge.Alive(structure)) structure = Find(key);
            HideForVision(key, structure);
        }
        private static void HideForVision(string key, object structure)
        {
            Record record; Records.TryGetValue(key, out record);
            if (GameBridge.Alive(structure))
            {
                object work = record != null && record.Work != null ? record.Work.Target : GameBridge.Member(structure, Slot(structure));
                NetAssetVision.ClosePanels(GameBridge.Member(structure, "InfoPanelController") ?? GameBridge.Resolve("Controllers.InfoPanelController"), structure, work);
                if (record != null && record.State != null && record.State.Workforce != null)
                    foreach (NetWorkOrders.WorkState state in record.State.Workforce) NetWorkOrders.ClearReplicaWorkers(GameBridge.Member(structure, state.Slot));
                foreach (string slot in new[] { "BuildWork", "ExtraAdaptationWork" })
                {
                    object native = GameBridge.Member(structure, slot); NetWorkOrders.ClearReplicaWorkers(native);
                    foreach (string ledger in new[] { "Cost", "TotalCost", "UsedResources" })
                    { IDictionary values = GameBridge.Member(native, ledger) as IDictionary; if (values != null) values.Clear(); }
                }
                object container = GameBridge.Member(structure, "ResourcesContainer");
                IDictionary resources = GameBridge.Member(container, "_resources") as IDictionary, locked = GameBridge.Member(container, "LockedResources") as IDictionary;
                if (resources != null)
                { var resourcesKeys = new List<object>(); foreach (object resource in resources.Keys) resourcesKeys.Add(resource); foreach (object resource in resourcesKeys) resources[resource] = 0f; }
                if (locked != null) locked.Clear(); if (container != null) WriteOptional(container, "_usedCapacity", 0);
                object scavenge = GameBridge.Member(structure, "ScavengeWork");
                IList crates = GameBridge.Member(scavenge, "ResourcesToFind") as IList; if (crates != null) crates.Clear();
                InvokeOptional(GameBridge.Member(structure, "BuildingMaterialChanger"), "SetShowingAdaptationProgress", false);
            }
            NetStructureOrders.HideForVision(key);
            Pending.Remove(key); Records.Remove(key); Applied.Remove(key); Displays.Remove(key);
        }
        internal static void ResetVision()
        {
            if (!Guest()) return;
            var keys = new HashSet<string>(Records.Keys, StringComparer.Ordinal); keys.UnionWith(Pending.Keys); keys.UnionWith(Displays.Keys); keys.UnionWith(Applied.Keys);
            Dictionary<string, object> structures = IndexStructures();
            foreach (string key in keys)
            {
                object structure; structures.TryGetValue(key, out structure);
                try { HideForVision(key, structure); } catch (Exception error) { ModPackLog.Warn("construction visibility cleanup: " + Detail(error)); }
            }
        }
        internal static void BeginVisionBaseline() { if (Enabled() && Guest()) BeginBaseline(true); }
        internal static void EndVisionBaseline() { if (Enabled() && Guest() && _visionBaseline) EndBaseline(); }
        private static void BeginBaseline(bool vision)
        { BaselineSeen.Clear(); Pending.Clear(); Applied.Clear(); Displays.Clear(); _pendingCursor = 0; _inBaseline = true; _visionBaseline = vision; }
        private static void EndBaseline()
        {
            if (!_inBaseline) return;
            try
            {
                if (!_visionBaseline) { FinishBaseline(); return; }
                Dictionary<string, object> structures = IndexStructures();
                var hidden = new HashSet<string>(Records.Keys, StringComparer.Ordinal); hidden.UnionWith(Pending.Keys); hidden.UnionWith(Applied.Keys); hidden.UnionWith(Displays.Keys);
                foreach (var pair in structures) if (Running(Phase(pair.Value))) hidden.Add(pair.Key);
                foreach (string key in hidden) if (!BaselineSeen.Contains(key))
                { object structure; structures.TryGetValue(key, out structure); HideForVision(key, structure); }
            }
            finally { _inBaseline = _visionBaseline = false; BaselineSeen.Clear(); }
        }
        public static void Receive(NetMessage message)
        {
            if (!Enabled() || !Guest() || message == null || message.Type != StateMessage) return;
            if (message.Payload == null || message.Payload.Length == 0 || message.Payload.Length > MaximumPacketBytes) throw new InvalidOperationException("施工状态消息长度无效");
            var reader = new NetReader(message.Payload); byte kind = reader.U8();
            if (kind == 0 || kind == 2)
            {
                if (reader.HasMore()) throw new InvalidOperationException("施工基线标记含有多余数据");
                if (kind == 0) BeginBaseline(false); else EndBaseline();
                return;
            }
            if (kind != 1) throw new InvalidOperationException("施工状态消息种类无效");
            int count = reader.U8(); if (count == 0 || count > BatchSize) throw new InvalidOperationException("施工状态数量无效");
            var states = new List<State>(); var keys = new HashSet<string>(StringComparer.Ordinal); int added = 0, unseen = 0;
            for (int i = 0; i < count; i++)
            { State state = ReadState(reader); if (!keys.Add(state.Key)) throw new InvalidOperationException("施工状态编号重复"); states.Add(state); if (!Pending.ContainsKey(state.Key)) { added++; if (!Applied.ContainsKey(state.Key)) unseen++; } }
            int tracked = Applied.Count; foreach (string key in Pending.Keys) if (!Applied.ContainsKey(key)) tracked++;
            if (reader.HasMore() || Pending.Count + added > MaximumStates || tracked + unseen > MaximumStates) throw new InvalidOperationException("施工状态不完整或等待队列已满");
            foreach (State state in states)
            {
                if (_inBaseline) BaselineSeen.Add(state.Key); State previous; int revision;
                if (Applied.TryGetValue(state.Key, out revision) && revision >= state.Revision
                    || Pending.TryGetValue(state.Key, out previous) && previous.Revision > state.Revision) continue;
                Pending[state.Key] = state;
            }
            ApplyPending();
        }
        private static State ReadState(NetReader reader)
        {
            var state = new State { Key = reader.Text(), Owner = reader.Text(), Draft = reader.Text(), Phase = reader.Text(), Slot = reader.Text(),
                Generation = reader.I32(), Revision = reader.I32(), City = reader.Bool(), Horizontal = reader.Bool(), Progress = reader.F32(),
                Partial = reader.F32(), Target = reader.F32(), Length = reader.F32(), Rotation = reader.F32(), Hp = reader.F32(), MaxHp = reader.F32(), StartPartial = reader.F32(), StartHealth = reader.F32() };
            if (!ValidText(state.Key, 512) || !ValidText(state.Owner, 128) || !ValidText(state.Draft, 512) || state.Generation <= 0 || state.Revision <= 0
                || state.Phase != "Constructing" && state.Phase != "ExtraAdapting" && state.Phase != "Completed" && state.Phase != "Abandoned" && state.Phase != "Empty"
                || Running(state.Phase) && state.Slot != (state.Phase == "ExtraAdapting" ? "ExtraAdaptationWork" : "BuildWork")
                || !Running(state.Phase) && state.Slot != "" || !Unit(state.Progress) || !Unit(state.Partial) || !Unit(state.Target)
                || !Unit(state.StartPartial) || !Unit(state.StartHealth)
                || !NetBasesPatches.ValidGeometry(state.Length, state.Rotation) || !Finite(state.Hp) || state.Hp < 0f || !Finite(state.MaxHp) || state.MaxHp < 0f)
                throw new InvalidOperationException("施工状态参数无效");
            ReadLedger(reader, state.Cost); ReadLedger(reader, state.Total); ReadLedger(reader, state.Used);
            foreach (var item in state.Cost) if (!state.Total.ContainsKey(item.Key) || item.Value > state.Total[item.Key]) throw new InvalidOperationException("施工材料台账无效");
            foreach (var item in state.Used) if (!state.Total.ContainsKey(item.Key) || item.Value > state.Total[item.Key]) throw new InvalidOperationException("施工已用材料台账无效");
            state.Materials = ReadContainer(reader);
            if (reader.Bool())
            {
                state.Loot = new Scavenge { Total = reader.F32(), Left = reader.F32(), Worked = reader.F32(), Discover = reader.F32(), OneDiscover = reader.F32() }; int count = reader.U16();
                if (!Finite(state.Loot.Total) || state.Loot.Total < 0f || !Finite(state.Loot.Left) || state.Loot.Left < 0f || state.Loot.Left > state.Loot.Total
                    || !Finite(state.Loot.Worked) || state.Loot.Worked < 0f || !Finite(state.Loot.Discover) || state.Loot.Discover < 0f
                    || !Finite(state.Loot.OneDiscover) || state.Loot.OneDiscover < 0f || count > 32768) throw new InvalidOperationException("施工搜刮状态无效");
                for (int i = 0; i < count; i++)
                { var crate = new Crate { Resource = reader.Text(), Quantity = reader.F32(), Maximum = reader.F32() }; if (!ValidText(crate.Resource, 128) || !Unit(crate.Quantity) || !Unit(crate.Maximum) || crate.Quantity > crate.Maximum) throw new InvalidOperationException("施工搜刮资源无效"); state.Loot.Crates.Add(crate); }
            }
            state.Workforce = NetWorkOrders.ReadStates(reader); return state;
        }
        private static void ReadLedger(NetReader reader, Dictionary<string, int> ledger)
        { int count = reader.U16(); if (count > MaximumResources) throw new InvalidOperationException("施工材料种类过多"); for (int i = 0; i < count; i++) { string key = reader.Text(); int value = reader.I32(); if (!ValidText(key, 128) || value < 0 || ledger.ContainsKey(key)) throw new InvalidOperationException("施工材料台账无效"); ledger.Add(key, value); } }

        public static void ApplyPending()
        {
            if (!Enabled() || !Guest() || Pending.Count == 0) return;
            var keys = new List<string>(Pending.Keys); int budget = Math.Min(32, keys.Count);
            if (_pendingCursor >= keys.Count) _pendingCursor = 0;
            var batch = new List<string>(budget);
            while (budget-- > 0)
            {
                string key = keys[_pendingCursor++]; if (_pendingCursor == keys.Count) _pendingCursor = 0;
                batch.Add(key);
            }
            Dictionary<string, object> structures = IndexStructures(batch);
            foreach (string key in batch)
            {
                State state = Pending[key]; object structure; structures.TryGetValue(key, out structure);
                if (!GameBridge.Alive(structure) || !Apply(structure, state)) continue;
                Applied[key] = state.Revision; Pending.Remove(key);
            }
        }
        private static void FinishBaseline()
        {
            foreach (object structure in Structures())
            {
                string key = Key(structure); if (key == null || BaselineSeen.Contains(key) || !Running(Phase(structure))) continue;
                string oldPhase = Phase(structure); object work = GameBridge.Member(structure, Slot(structure));
                _mirror++;
                try
                {
                    PrepareMirrorRetirement(work); Invoke(work, "CancelWork");
                    if (Running(Phase(structure))) ChangeState(structure, oldPhase == "ExtraAdapting" ? "Completed" : GameBridge.Member(structure, "PartialBuildingHandler") != null ? "Abandoned" : "Empty");
                    if (oldPhase != "ExtraAdapting") { NetCoop.ForgetStructure(key, NetCoop.OwnerOfStructure(structure)); NetStructureOrders.StructureRemoved(key); }
                    Records.Remove(key); Displays.Remove(key); Applied.Remove(key);
                }
                finally { _mirror--; }
            }
            var stale = new List<string>(); foreach (string key in Records.Keys) if (!BaselineSeen.Contains(key)) stale.Add(key);
            foreach (string key in stale) Records.Remove(key);
        }
        private static bool Apply(object structure, State state)
        {
            _mirror++;
            try
            {
                if (state.City != (GameBridge.Member(structure, "PartialBuildingHandler") != null)) return false;
                object work = GameBridge.Member(structure, state.Slot); Record record; bool mapped = Records.TryGetValue(state.Key, out record);
                bool replace = mapped && record.Generation != state.Generation;
                if (replace && Running(Phase(structure)))
                { object oldWork = GameBridge.Member(structure, Slot(structure)); PrepareMirrorRetirement(oldWork); Invoke(oldWork, "CancelWork"); work = null; }
                if (Running(state.Phase))
                {
                    NetStructureOrders.StructureCreated(state.Key);
                    string owner = NetCoop.OwnerOfStructure(structure);
                    if (owner != null && owner != state.Owner) return false;
                    if (!NetCoop.BindStructure(structure, state.Owner)) return false;
                    object draft = DraftFor(structure, state.Draft); if (draft == null) return false;
                    if (!ReferenceEquals(draft, GameBridge.Member(structure, "Draft"))) Invoke(structure, "SetDraft", draft);
                    SetGeometry(structure, state); ApplyScavenge(structure, state.Loot);
                    if (Phase(structure) != state.Phase || work == null) ChangeState(structure, state.Phase);
                    work = GameBridge.Member(structure, state.Slot); if (work == null) return false;
                    if (state.Phase == "ExtraAdapting") { Invoke(work, "SetStartPartialValue", state.StartPartial); Invoke(work, "SetStartHealthDiff", state.StartHealth); }
                    ApplyLedger(work, "Cost", state.Cost); ApplyLedger(work, "TotalCost", state.Total); ApplyLedger(work, "UsedResources", state.Used);
                    Invoke(work, "SetProgress", state.Progress, true);
                    if (state.Phase == "Constructing") RefreshConstructionProgress(structure, state.Progress);
                    if (state.City && state.Phase == "ExtraAdapting") InvokeOptional(structure, "UpdateExtraAdaptationIconProgress", state.Progress);
                    SetGeometry(structure, state); ApplyScavenge(structure, state.Loot);
                }
                else
                {
                    if (Running(Phase(structure)))
                    { object previous = GameBridge.Member(structure, Slot(structure)); PrepareMirrorRetirement(previous); }
                    if (Phase(structure) != state.Phase) ChangeState(structure, state.Phase);
                    SetGeometry(structure, state);
                    if (state.Phase == "Abandoned" || state.Phase == "Empty")
                    { NetCoop.ForgetStructure(state.Key, state.Owner); NetStructureOrders.StructureRemoved(state.Key); }
                }
                ApplyContainer(GameBridge.Member(structure, "ResourcesContainer"), state.Materials);
                object health = GameBridge.Member(structure, "Health"); if (health != null) { InvokeOptional(health, "SetMaxHpWithoutIncrease", state.MaxHp); InvokeOptional(health, "SetHp", state.Hp); }
                if (Running(state.Phase))
                { Records[state.Key] = new Record { Structure = new WeakReference(structure), Work = work == null ? null : new WeakReference(work), Generation = state.Generation, State = state }; Displays[state.Key] = state; }
                else { Records.Remove(state.Key); Displays.Remove(state.Key); }
                RefreshPanel(structure, work, state);
                return NetWorkOrders.Apply(structure, state.Workforce);
            }
            catch (Exception error) { ModPackLog.Warn("construction mirror: " + Detail(error)); return false; }
            finally { _mirror--; }
        }
        private static void SetGeometry(object structure, State state)
        {
            if (!state.City) return; object partial = GameBridge.Member(structure, "PartialBuildingHandler"), material = GameBridge.Member(structure, "BuildingMaterialChanger");
            MethodInfo style = Method(material, "SetAdaptationStyle", 1); if (style == null) throw new MissingMethodException("SetAdaptationStyle");
            style.Invoke(material, new[] { Enum.Parse(style.GetParameters()[0].ParameterType, state.Horizontal ? "Horizontal" : "Vertical") });
            InvokeOptional(material, "SetLength", state.Length); InvokeOptional(material, "SetRotation", state.Rotation);
            Invoke(partial, "SetTargetValue", state.Target); Invoke(partial, "SetCurrentPartialValue", state.Partial);
            InvokeOptional(material, "SetAdaptationValue", state.Partial);
            InvokeOptional(material, "SetShowingAdaptationProgress", Running(state.Phase));
        }
        private static void ApplyLedger(object target, string member, Dictionary<string, int> values)
        {
            IDictionary dictionary = GameBridge.Member(target, member) as IDictionary;
            if (dictionary == null) { if (values.Count != 0) throw new MissingMemberException(member); return; }
            Type resource = dictionary.GetType().GetGenericArguments()[0]; var parsed = new List<KeyValuePair<object, int>>();
            foreach (var item in values) parsed.Add(new KeyValuePair<object, int>(Enum.Parse(resource, item.Key), item.Value));
            dictionary.Clear(); foreach (var item in parsed) dictionary.Add(item.Key, item.Value);
        }
        private static void ApplyScavenge(object structure, Scavenge loot)
        {
            if (loot == null) return; object work = GameBridge.Member(structure, "ScavengeWork");
            if (work == null) work = CreateScavengeWork(structure);
            if (work == null) throw new MissingMemberException("ScavengeWork");
            IList crates = GameBridge.Member(work, "ResourcesToFind") as IList; if (crates == null) throw new MissingMemberException("ResourcesToFind");
            Type crateType = crates.GetType().GetGenericArguments()[0]; var pending = new List<object>();
            if (loot.Crates.Count > 0)
            {
                ConstructorInfo create = null; foreach (ConstructorInfo c in crateType.GetConstructors()) if (c.GetParameters().Length == 3 && c.GetParameters()[0].ParameterType.IsEnum) { create = c; break; }
                if (create == null) throw new MissingMethodException("ResourceCrate constructor");
                foreach (Crate crate in loot.Crates) pending.Add(create.Invoke(new[] { Enum.Parse(create.GetParameters()[0].ParameterType, crate.Resource), (object)crate.Quantity, crate.Maximum }));
            }
            crates.Clear(); foreach (object crate in pending) crates.Add(crate);
            WriteOptional(structure, "<HadResourcesToFind>k__BackingField", loot.Crates.Count > 0);
            Write(work, "_timeToScavenge", loot.Total); Write(work, "_timeLeftToScavenge", loot.Left);
            WriteOptional(work, "_timeScavenged", loot.Worked); WriteOptional(work, "_discoverTime", loot.Discover); WriteOptional(work, "_oneDiscoverTime", loot.OneDiscover);
        }
        internal static object CreateScavengeWork(object structure)
        {
            if (structure == null) return null;
            // 0.26.12.15 split validation from resource generation and made the
            // constructor return whether it actually created the work. Guest mirrors
            // need an empty work now and inject the host's exact crates afterwards.
            MethodInfo current = ScavengeInitializer(structure, "TryInitializeScavengeWork", true);
            if (current != null)
            {
                current.Invoke(structure, new[] { Activator.CreateInstance(current.GetParameters()[0].ParameterType) });
                return GameBridge.Member(structure, "ScavengeWork");
            }
            MethodInfo legacy = ScavengeInitializer(structure, "InitializeScavengeWork", false);
            if (legacy == null) return null;
            legacy.Invoke(structure, new[] { Activator.CreateInstance(legacy.GetParameters()[0].ParameterType) });
            return GameBridge.Member(structure, "ScavengeWork");
        }
        private static MethodInfo ScavengeInitializer(object structure, string name, bool requireResult)
        {
            foreach (MethodInfo method in structure.GetType().GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.Name != name || requireResult && method.ReturnType != typeof(bool)) continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1) continue;
                Type parameter = parameters[0].ParameterType;
                if (!parameter.IsInterface && !parameter.IsAbstract && typeof(IList).IsAssignableFrom(parameter))
                    return method;
            }
            return null;
        }
        internal static void WriteContainer(NetWriter writer, Container state)
        {
            writer.Bool(state != null);
            if (state == null) return;
            if (state.Resources.Count > MaximumResources || state.Locked.Count > MaximumResources)
                throw new InvalidOperationException("资源种类过多");
            writer.I32(state.Capacity).U16((ushort)state.Resources.Count);
            foreach (var item in state.Resources) writer.Text(item.Key).F32(item.Value);
            WriteLedger(writer, state.Locked);
        }
        internal static Container ReadContainer(NetReader reader)
        {
            if (!reader.Bool()) return null;
            var state = new Container { Capacity = reader.I32() };
            int count = reader.U16();
            if (state.Capacity < 0 || count > MaximumResources) throw new InvalidOperationException("资源容器无效");
            for (int i = 0; i < count; i++)
            {
                string resource = reader.Text(); float amount = reader.F32();
                if (!ValidText(resource, 128) || !Finite(amount) || amount < 0f || state.Resources.ContainsKey(resource))
                    throw new InvalidOperationException("资源数量无效");
                state.Resources.Add(resource, amount);
            }
            ReadLedger(reader, state.Locked);
            UsedCapacity(state);
            return state;
        }
        internal static void ApplyContainer(object target, Container state)
        {
            if (state == null) return; if (target == null) throw new MissingMemberException("construction resource container");
            // The two supported games name the backing field _lr / lockedResources.
            // Both expose the very same mutable dictionary through LockedResources.
            IDictionary resources = GameBridge.Member(target, "_resources") as IDictionary, locked = GameBridge.Member(target, "LockedResources") as IDictionary;
            if (resources == null || locked == null) throw new MissingMemberException("construction container backing fields");
            Type resourceType = resources.GetType().GetGenericArguments()[0];
            var parsed = new Dictionary<object, float>(); var parsedLocked = new Dictionary<object, int>();
            foreach (var item in state.Resources) parsed.Add(Enum.Parse(resourceType, item.Key), item.Value);
            foreach (var item in state.Locked) parsedLocked.Add(Enum.Parse(resourceType, item.Key), item.Value);
            int used = UsedCapacity(state);
            var keys = new List<object>(); foreach (object key in resources.Keys) keys.Add(key); foreach (object key in keys) resources[key] = 0f;
            foreach (var item in parsed) resources[item.Key] = item.Value; locked.Clear(); foreach (var item in parsedLocked) locked[item.Key] = item.Value;
            Write(target, "_capacity", state.Capacity); Write(target, "_usedCapacity", used);
        }
        private static int UsedCapacity(Container state)
        {
            double used = 0; var keys = new HashSet<string>(state.Resources.Keys, StringComparer.Ordinal); foreach (string key in state.Locked.Keys) keys.Add(key);
            foreach (string key in keys) { float quantity; int locked; state.Resources.TryGetValue(key, out quantity); state.Locked.TryGetValue(key, out locked); used += Math.Max(Math.Ceiling(quantity), locked); if (used > int.MaxValue) throw new InvalidOperationException("施工容器容量超限"); }
            return (int)used;
        }
        public static void CostPresentationPrefix(object __0, object __1, ref float __2, ref float __3)
        {
            if (!Enabled() || !Guest() || __1 == null) return; State state; string key = Key(__0);
            if (key == null || !Displays.TryGetValue(key, out state)) return; int total, used;
            if (!state.Total.TryGetValue(__1.ToString(), out total)) return; state.Used.TryGetValue(__1.ToString(), out used); float crates = 0f;
            if (state.Materials != null) state.Materials.Resources.TryGetValue(__1.ToString(), out crates);
            __2 = used + (float)Math.Ceiling(crates); __3 = total;
        }
        private static void RefreshPanel(object structure, object work, State state)
        {
            object controller = GameBridge.Member(structure, "InfoPanelController");
            foreach (string name in new[] { "CurrentDisplayedPanel", "CurrentSecondDisplayedPanel" })
            {
                object panel = GameBridge.Member(controller, name); if (panel == null || !ReferenceEquals(GameBridge.Member(panel, "Structure"), structure)) continue;
                if (!ReferenceEquals(GameBridge.Member(panel, "_displayedWork"), work)) { InvokeOptional(structure, "ShowProperInfoPanel"); continue; }
                InvokeOptional(panel, "UpdateProgressPercent", state.Progress); InvokeOptional(work, "ForceResourcesUpdate");
            }
        }
        private static object DraftFor(object structure, string id)
        {
            object existing = GameBridge.Member(structure, "Draft"); if (Text(existing, "Id") == id) return existing;
            Type datasType = ReflectionUtil.FindType("Data.Building.BuildingsDatas"); PropertyInfo property = datasType == null ? null : datasType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            object datas = property == null ? null : property.GetValue(null, null); return InvokeOptional(datas, "GetPlaceableObjectDraftById", id);
        }
        private static void PrepareMirrorRetirement(object work)
        {
            if (work == null) return;
            // These rosters are host display data. Native deletion would otherwise
            // unassign each resident's actual CurrentWork in the guest's world.
            Invoke(GameBridge.Member(work, "_workers"), "Clear");
            Invoke(GameBridge.Member(work, "_workersWorking"), "Clear");
            IDictionary used = GameBridge.Member(work, "UsedResources") as IDictionary; if (used != null) used.Clear();
        }
        internal static void RefreshConstructionProgress(object structure, float progress)
        { InvokeOptional(structure, "SetConstructionProgress", progress); }

        private static void ChangeState(object structure, string phase)
        {
            object machine = GameBridge.Member(structure, "StateMachine"); MethodInfo method = Method(machine, "ChangeTo", 2);
            if (method == null) throw new MissingMethodException("ChangeTo"); Type type = method.GetParameters()[0].ParameterType;
            object state = type.IsEnum ? Enum.Parse(type, phase) : (object)phase; method.Invoke(machine, new[] { state, (object)false });
        }
        private static List<object> Structures(bool periodic = false, IEnumerable<string> requested = null)
        {
            if (Snapshot != null) return Snapshot() ?? new List<object>();
            var result = new List<object>(); var seen = new HashSet<object>();
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            foreach (string name in new[] { "BuildingsController", "FarmlandsController", "TowersController", "WallsController", "GatesController", "FishermanStructureController", "ClayPitStructureController" })
            {
                object controller = GameBridge.Member(router, name); if (controller == null && name == "BuildingsController") controller = GameBridge.Resolve("Controllers.BuildingsController");
                if (name == "BuildingsController")
                {
                    // A guest may still have an untouched lot for a host construction.
                    // Resolve those IDs directly, not through its local interaction list.
                    var index = GameBridge.Member(controller, "BuildingsToId") as IDictionary;
                    if (requested != null && index != null)
                    {
                        foreach (string key in requested)
                        {
                            long id;
                            if (!long.TryParse(key, out id)) continue;
                            object item = index[id];
                            if (GameBridge.Alive(item) && seen.Add(item)) result.Add(item);
                        }
                        continue;
                    }
                    var active = periodic ? GameBridge.Member(controller, "BuildingsWithInteraction") as IEnumerable : null;
                    if (active != null)
                    {
                        foreach (object item in active) if (GameBridge.Alive(item) && seen.Add(item)) result.Add(item);
                        // Cancellation may already have removed the work from the native list.
                        foreach (Record record in Records.Values)
                        {
                            object item = record.Structure == null ? null : record.Structure.Target;
                            if (GameBridge.Alive(item) && seen.Add(item)) result.Add(item);
                        }
                        continue;
                    }
                }
                IEnumerable all = (GameBridge.Member(controller, "Objects") ?? GameBridge.Member(controller, "Buildings") ?? GameBridge.Member(controller, "Gates")) as IEnumerable;
                if (all == null) continue; foreach (object item in all) if (GameBridge.Alive(item) && seen.Add(item)) result.Add(item);
            }
            return result;
        }
        private static object Find(string key)
        { object found = null; foreach (object item in Structures(false, new[] { key })) if (Key(item) == key) { if (found != null) return null; found = item; } return found; }
        private static Dictionary<string, object> IndexStructures(IEnumerable<string> requested = null)
        { var index = new Dictionary<string, object>(StringComparer.Ordinal); foreach (object item in Structures(false, requested)) { string key = Key(item); if (string.IsNullOrEmpty(key)) continue; if (index.ContainsKey(key)) index[key] = null; else index.Add(key, item); } return index; }
        private static void PruneDeadRecords()
        { var dead = new List<string>(); foreach (var item in Records) if (item.Value.Structure == null || !GameBridge.Alive(item.Value.Structure.Target)) dead.Add(item.Key); foreach (string key in dead) Records.Remove(key); }
        private static bool Equal(byte[] a, byte[] b) { if (a == null || b == null || a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
        private static bool ValidText(string text, int max) { return !string.IsNullOrEmpty(text) && text.Length <= max; }
        private static bool Unit(float value) { return Finite(value) && value >= 0f && value <= 1f; }
        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
        private static string Detail(Exception error) { return (error.InnerException ?? error).Message; }
        private static MethodInfo Method(object target, string name, int count)
        { return target == null ? null : GameBridge.Method(target.GetType(), name, count); }
        private static object Invoke(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); if (method == null) throw new MissingMethodException(name); return method.Invoke(target, args); }
        private static object InvokeOptional(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); return method == null ? null : method.Invoke(target, args); }
        private static FieldInfo Field(object target, string name)
        { return target == null ? null : GameBridge.DeclaredField(target.GetType(), name); }
        private static void Write(object target, string name, object value)
        { FieldInfo field = Field(target, name) ?? Field(target, "<" + name + ">k__BackingField"); if (field == null) throw new MissingFieldException(name); field.SetValue(target, value); }
        private static void WriteOptional(object target, string name, object value)
        { FieldInfo field = Field(target, name); if (field != null) field.SetValue(target, value); }
    }
}
