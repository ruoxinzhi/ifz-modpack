using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Native vehicles and their repair work, owned by a seat even after dismounting.</summary>
    public static class NetVehicleRepairs
    {
        public const byte CommandKind = 29, StateMessage = 31;
        public const byte Start = 1, Cancel = 2, Take = 3, ArrangeWorkers = 4;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.vehicle-repairs";
        private const int MaximumVehicles = 16384, MaximumWorkers = 16384;
        private const int PendingFailureLimit = 3;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<string, string> Owners = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Job> Jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
        private static readonly Dictionary<string, State> Pending = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> PendingFailures = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> PendingRetryAt = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, byte[]> Last = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private static readonly HashSet<string> Known = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Motion> Motions = new Dictionary<string, Motion>(StringComparer.Ordinal);
        private static readonly Dictionary<string, VehicleWatch> Watches = new Dictionary<string, VehicleWatch>(StringComparer.Ordinal);
        private static readonly List<VehicleWatch> Fleet = new List<VehicleWatch>();
        private static int _priorityCursor;
        private static readonly List<WeakReference> Panels = new List<WeakReference>();
        private static readonly JsonSerializerSettings NativeVehicleJsonSettings = CreateNativeVehicleJsonSettings();
        private static bool _receivingBaseline, _visionBaseline;
        private static int _generation, _mirror, _executing, _cursor, _pendingCursor, _bindingVisuals;
        private static float _nextTick;
        private sealed class VehicleWatch
        {
            internal readonly object Vehicle;
            internal readonly string Key;
            private readonly object _health;
            private readonly EventInfo _updated;
            internal bool Dirty, Damaged, Polled;
            internal float RecentUntil;

            internal VehicleWatch(object vehicle, string key)
            {
                Vehicle = vehicle; Key = key;
                _health = GameBridge.Member(vehicle, "Health");
                if (_health == null) return;
                _updated = _health.GetType().GetEvent("OnHealthUpdated", Instance);
                if (_updated != null && _updated.EventHandlerType == typeof(Action))
                    _updated.AddEventHandler(_health, (Action)HealthChanged);
                Damaged = Number(_health, "Hp") < Number(_health, "MaxHp");
            }

            private void HealthChanged() { Dirty = true; }
            internal void Detach()
            {
                if (_updated != null && _updated.EventHandlerType == typeof(Action))
                    _updated.RemoveEventHandler(_health, (Action)HealthChanged);
            }
            internal void Poll(float now)
            {
                Polled = true;
                Dirty = false;
                if (_health != null) Damaged = Number(_health, "Hp") < Number(_health, "MaxHp");
                NetMessage message = Pack(Describe(Vehicle));
                byte[] previous;
                if (Last.TryGetValue(Key, out previous))
                {
                    if (SameBytes(previous, message.Payload)) return;
                    RecentUntil = now + .5f;
                }
                Last[Key] = message.Payload;
                if (Publish != null) Publish(message);
            }
        }
        public static Func<bool> Active, GuestMode, CanSend;
        public static Func<string> MySeat;
        public static Action<Intent> Submit;
        public static Action<NetMessage> Publish;
        public static Action<string> Say;
        public static Func<List<object>> Snapshot;

        private sealed class UnityVector3JsonConverter : JsonConverter
        {
            public override bool CanConvert(Type objectType) { return objectType == typeof(Vector3); }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                Vector3 vector = (Vector3)value;
                writer.WriteStartObject();
                writer.WritePropertyName("x"); writer.WriteValue(vector.x);
                writer.WritePropertyName("y"); writer.WriteValue(vector.y);
                writer.WritePropertyName("z"); writer.WriteValue(vector.z);
                writer.WriteEndObject();
            }

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue,
                JsonSerializer serializer)
            {
                JObject value = JObject.Load(reader);
                JToken x = value["x"], y = value["y"], z = value["z"];
                if (x == null || y == null || z == null)
                    throw new JsonSerializationException("vehicle vector must contain x, y and z");
                return new Vector3((float)x, (float)y, (float)z);
            }
        }

        private static JsonSerializerSettings CreateNativeVehicleJsonSettings()
        {
            var settings = new JsonSerializerSettings { MaxDepth = 64, TypeNameHandling = TypeNameHandling.None };
            settings.Converters.Add(new UnityVector3JsonConverter());
            return settings;
        }

        internal static string SerializeNativeVehicle(object native)
        { return JsonConvert.SerializeObject(native, NativeVehicleJsonSettings); }

        public sealed class Intent
        {
            public byte Kind, WorkKind;
            public string Key = "";
            public int Generation, GroupHandle, Amount = 1;
            public bool Queued, All;
        }
        private sealed class Job { public WeakReference Work; public int Generation; public WorkState State; }
        private sealed class Motion
        { public WeakReference Vehicle; public Vector3 From, To; public float At; }
        private sealed class WorkState
        {
            public int Generation, Maximum, Initial, Priority, Tired;
            public float Progress, Repairing, RepairTime, ResourceTime, ConsumeTime, Previous, HealthDiff;
            public string Resources = "[]";
            public readonly List<string> People = new List<string>();
            public readonly Dictionary<string, int> Remaining = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Starting = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Used = new Dictionary<string, int>(StringComparer.Ordinal);
        }
        private sealed class State
        {
            public string Key, Owner, VehicleJson; public int OwnerHandle; public WorkState Work; public Vector3 Position;
        }
        private static bool Enabled() { return Active != null && Active(); }
        private static bool Guest() { return GuestMode != null && GuestMode(); }
        private static void Notice(string message) { if (Say != null) Say(message); }
        private static string Key(object vehicle) { return GameBridge.Member(vehicle, "Id") as string; }
        private static bool Flag(object target, string name) { return Equals(GameBridge.Member(target, name), true); }
        private static float Number(object target, string name) { return Convert.ToSingle(GameBridge.Member(target, name) ?? 0f); }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId); int count = 0;
            count += Hook("UI.InfoPanels.AbandonedVehiclePanelInfo", "StartRepair", "StartFromPanel");
            count += Hook("UI.InfoPanels.SquadPanelInfo", "StartRepair", "StartFromSquad");
            count += Hook("UI.InfoPanels.VehicleInRepairPanel", "OnCancelButtonClicked", "CancelFromPanel");
            count += Hook("Gameplay.Units.Player.OrdersHandlers", "GiveOrder", "TakeOrderPrefix");
            count += Hook("Gameplay.Vehicles.Vehicle", "CustomUpdate", "SimulationPrefix");
            Type repairVehicle = ReflectionUtil.FindType("Gameplay.Vehicles.Vehicle");
            MethodInfo initRepair = repairVehicle == null ? null : repairVehicle.GetMethod("InitRepairWork", Instance);
            if (initRepair != null)
            { Harmony.Patch(initRepair, new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod("RepairPrefix")), new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod("RepairPostfix"))); count++; }
            count += Hook("Gameplay.Vehicles.Vehicle", "DestroyVehicle", "DestroyingPrefix");
            count += Hook("Gameplay.Vehicles.Vehicle", "OnDestroyExplicitly", "DestroyingPrefix");
            count += Hook("Gameplay.Units.Player.AmmunitionHandler", "AddAmmo", "VisualEconomyPrefix");
            count += Hook("Gameplay.Units.ItemsContainer", "TryRefillAmmo", "VisualEconomyPrefix");
            Type panel = ReflectionUtil.FindType("UI.InfoPanels.WorkersCountChanger");
            MethodInfo setWork = panel == null ? null : panel.GetMethod("SetWork", Instance);
            if (setWork != null) { Harmony.Patch(setWork, null, new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod("WorkPanelPostfix"))); count++; }
            Type workBase = ReflectionUtil.FindType("Gameplay.Units.Player.Workers.WorkSystem.WorkBase");
            MethodInfo tired = workBase == null ? null : workBase.GetMethod("GetTiredWorkersCount", Instance);
            if (tired != null) { Harmony.Patch(tired, null, new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod("TiredPostfix"))); count++; }
            Type vehicle = ReflectionUtil.FindType("Gameplay.Vehicles.Vehicle");
            MethodInfo owner = vehicle == null ? null : vehicle.GetMethod("AssignOwner", Instance);
            if (owner != null)
            { Harmony.Patch(owner, null, new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod("OwnerPostfix"))); count++; }
            Type work = ReflectionUtil.FindType("VehicleRepairWork");
            MethodInfo execute = work == null ? null : work.GetMethod("Execute", Instance);
            if (execute != null)
            {
                Harmony.Patch(execute, new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod("ExecutePrefix").MakeGenericMethod(execute.ReturnType)), null); count++;
            }
            return count;
        }
        private static int Hook(string typeName, string methodName, string prefix)
        {
            Type type = ReflectionUtil.FindType(typeName); MethodInfo method = type == null ? null : type.GetMethod(methodName, Instance);
            if (method == null) return 0;
            Harmony.Patch(method, new HarmonyMethod(typeof(NetVehicleRepairs).GetMethod(prefix)), null); return 1;
        }
        public static void RemoveAll()
        { Harmony.UnpatchAll(HarmonyId); Reset(); Active = GuestMode = CanSend = null; MySeat = null; Submit = null; Publish = null; Say = null; Snapshot = null; }
        public static void Reset()
        { Owners.Clear(); Jobs.Clear(); _generation = 0; ResetTransport(); }
        public static void ResetTransport()
        {
            foreach (VehicleWatch watch in Watches.Values) watch.Detach();
            Watches.Clear(); Fleet.Clear(); _priorityCursor = 0;
            Pending.Clear(); PendingFailures.Clear(); PendingRetryAt.Clear(); Last.Clear(); Known.Clear(); Seen.Clear();
            Motions.Clear(); Panels.Clear(); _receivingBaseline = _visionBaseline = false;
            _mirror = _executing = _cursor = _pendingCursor = _bindingVisuals = 0; _nextTick = 0f;
        }
        public static bool HasSaveState { get { return Owners.Count > 0; } }
        public static void CollectRecoveryAssetOwners(HashSet<string> into)
        { if (into != null) foreach (string owner in Owners.Values) if (!string.IsNullOrEmpty(owner)) into.Add(owner); }
        public static Dictionary<string, string> ExportOwners() { return new Dictionary<string, string>(Owners, StringComparer.Ordinal); }
        public static void ImportOwners(Dictionary<string, string> owners)
        {
            var validated = new Dictionary<string, string>(StringComparer.Ordinal);
            if (owners != null)
            {
                if (owners.Count > MaximumVehicles) throw new InvalidOperationException("车辆归属记录过多");
                foreach (var pair in owners)
                {
                    if (string.IsNullOrEmpty(pair.Key) || pair.Key.Length > 512 || string.IsNullOrEmpty(pair.Value) || pair.Value.Length > 128) throw new InvalidOperationException("车辆归属记录无效");
                    validated.Add(pair.Key, pair.Value);
                }
            }
            Owners.Clear(); foreach (var pair in validated) Owners.Add(pair.Key, pair.Value);
            if (Enabled() && !Guest()) foreach (object vehicle in Vehicles()) BindOwnerConsumers(vehicle);
        }
        public static string OwnerOf(object vehicle)
        {
            if (!GameBridge.Alive(vehicle)) return null;
            string owner = NetCoop.OwnerOfGroup(GameBridge.Member(vehicle, "Owner"));
            string key = Key(vehicle);
            if (!string.IsNullOrEmpty(owner))
            {
                string previous;
                if (!string.IsNullOrEmpty(key) && (!Owners.TryGetValue(key, out previous) || previous != owner))
                { Owners[key] = owner; if (!Guest()) NetCoop.MarkDirty(); }
                return owner;
            }
            return key != null && Owners.TryGetValue(key, out owner) ? owner : null;
        }
        public static string OwnerOfWork(object work)
        { return OwnerOf(GameBridge.Member(work, "VehicleBeingRepaired")); }
        public static void OwnerPostfix(object __instance)
        { if (Enabled() && (!Guest() || _mirror > 0)) { OwnerOf(__instance); if (!Guest()) BindOwnerConsumers(__instance); } }
        public static bool MutationPrefix() { return !Enabled() || !Guest() || _mirror > 0 || !NetBuild.NativeWorldReady(); }
        public static bool RepairPrefix(object __instance)
        { if (!MutationPrefix()) return false; if (Enabled() && !Guest()) BindOwnerConsumers(__instance); return true; }
        public static void RepairPostfix(object __instance)
        { if (Enabled() && !Guest()) { BindOwnerConsumers(__instance); Generation(__instance, GameBridge.Member(__instance, "RepairWork")); } }
        private static void BindOwnerConsumers(object vehicle)
        {
            if (!GameBridge.Alive(vehicle)) return; string owner = OwnerOf(vehicle); if (string.IsNullOrEmpty(owner)) return;
            object purse = NetEconomy.PurseFor(owner); if (purse == null) return;
            NetEconomy.BindConsumer(vehicle, purse); NetEconomy.BindConsumer(GameBridge.Member(vehicle, "RepairWork"), purse);
        }
        public static void DestroyingPrefix(object __instance)
        {
            if (!Enabled()) return; object work = GameBridge.Member(__instance, "RepairWork");
            if (work != null) RetireWork(work);
        }
        private static void RetireWork(object work)
        {
            // Replica workers are a display roster, not native assignments. Native
            // Work.RemoveWorker would otherwise unassign their actual local work.
            if (Guest())
            {
                IList people = GameBridge.Member(work, "_workers") as IList; if (people != null) people.Clear();
                InvokeOptional(GameBridge.Member(work, "_workersWorking"), "Clear");
            }
            Invoke(work, "DeleteWork");
        }
        public static bool SimulationPrefix() { return !Enabled() || !Guest(); }
        public static bool VisualEconomyPrefix() { return !Enabled() || !Guest() || _bindingVisuals == 0; }
        public static void WorkPanelPostfix(object __instance)
        {
            if (!Enabled() || !Guest() || GameBridge.Member(GameBridge.Member(__instance, "_work"), "VehicleBeingRepaired") == null) return;
            for (int i = Panels.Count - 1; i >= 0; i--)
            { if (!GameBridge.Alive(Panels[i].Target)) Panels.RemoveAt(i); else if (ReferenceEquals(Panels[i].Target, __instance)) return; }
            if (Panels.Count >= 64) Panels.RemoveAt(0); Panels.Add(new WeakReference(__instance));
        }
        public static void TiredPostfix(object __instance, ref int __result)
        {
            if (!Enabled() || !Guest()) return; string key = Key(GameBridge.Member(__instance, "VehicleBeingRepaired")); Job job;
            if (key != null && Jobs.TryGetValue(key, out job) && ReferenceEquals(job.Work.Target, __instance) && job.State != null) __result = job.State.Tired;
        }
        private static void RefreshPanels(object work)
        {
            for (int i = Panels.Count - 1; i >= 0; i--)
            { object panel = Panels[i].Target; if (!GameBridge.Alive(panel)) Panels.RemoveAt(i); else if (ReferenceEquals(GameBridge.Member(panel, "_work"), work)) Invoke(panel, "UpdateWorkersCounter"); }
        }
        public static bool ExecutePrefix<T>(ref T __result)
        {
            if (!Enabled() || !Guest()) return true;
            __result = (T)Enum.Parse(typeof(T), "InProgress"); return false;
        }
        public static bool StartFromPanel(object __instance)
        {
            if (!Enabled() || _mirror > 0) return true;
            object vehicle = GameBridge.Member(__instance, "_vehicle");
            return Route(new Intent { Kind = Start, Key = Key(vehicle) });
        }
        public static bool StartFromSquad(object __instance)
        {
            if (!Enabled() || _mirror > 0) return true;
            object handler = GameBridge.Member(GameBridge.Member(__instance, "Squad"), "VehicleHandler");
            return Route(new Intent { Kind = Start, Key = Key(GameBridge.Member(handler, "Vehicle")) });
        }
        public static bool CancelFromPanel(object __instance)
        {
            if (!Enabled() || _mirror > 0) return true;
            object work = GameBridge.Member(__instance, "_displayedWork");
            object vehicle = GameBridge.Member(work, "VehicleBeingRepaired") ?? GameBridge.Member(__instance, "_displayedVehicle");
            string key = Key(vehicle); int generation = Generation(vehicle, work);
            return Route(new Intent { Kind = Cancel, Key = key, Generation = generation });
        }
        private static bool Route(Intent intent)
        {
            string mine = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(mine) || string.IsNullOrEmpty(intent.Key))
            { Notice("车辆尚未同步，请稍后重试。"); return false; }
            if (Guest())
            {
                if (CanSend == null || !CanSend() || Submit == null) Notice("世界尚未同步，车辆操作没有发出。");
                else { Submit(intent); Notice("车辆操作已发给房主，正在确认。"); }
                return false;
            }
            string keep = NetCoop.CurrentOwner;
            try { NetCoop.Enter(mine); string error = Execute(intent); if (error != null) Notice(error); }
            finally { NetCoop.Enter(keep); }
            return false;
        }
        public static bool TakeOrderPrefix(object __instance, object order, bool clearOrders, bool overrideClearByShifting)
        {
            if (!Enabled() || _mirror > 0 || _executing > 0 || order == null
                || order.GetType().FullName != "Gameplay.Units.Orders.TakeVehicleOrder") return true;
            object group = GameBridge.Member(__instance, "_group"), vehicle = GameBridge.Member(order, "Vehicle");
            string mine = MySeat == null ? null : MySeat(), owner = OwnerOf(vehicle);
            if (NetCoop.OwnerOfGroup(group) != mine || owner != null && owner != mine)
            { ReleaseTakeOrder(order, vehicle); Notice("不能使用其他玩家的车辆。"); return false; }
            if (!Guest()) return true;
            bool shift = Flag(GameBridge.Member(__instance, "_gameKeysController"), "IsShifPressed");
            try
            {
                return Route(new Intent { Kind = Take, Key = Key(vehicle), GroupHandle = NetGroups.HandleOf(group),
                    Queued = !clearOrders || overrideClearByShifting && shift });
            }
            finally { ReleaseTakeOrder(order, vehicle); }
        }
        private static void ReleaseTakeOrder(object order, object vehicle)
        {
            if (vehicle == null) return;
            // These subscriptions are installed in the native constructor, before
            // OrdersQueue assigns Group. End() cannot run on an intercepted order.
            foreach (var signal in new[] { new[] { "OnDestroyed", "HandleVehicleDestruction" }, new[] { "OnOwnerChanged", "HandleOwnerChanged" } })
            {
                EventInfo notification = vehicle.GetType().GetEvent(signal[0], Instance);
                MethodInfo callback = Method(order, signal[1], 1);
                if (notification != null && callback != null) notification.RemoveEventHandler(vehicle, Delegate.CreateDelegate(notification.EventHandlerType, order, callback));
            }
        }
        public static bool TryWorkUi(object panel, MethodBase method, object[] args)
        {
            object work = GameBridge.Member(panel, "_work"), vehicle = GameBridge.Member(work, "VehicleBeingRepaired");
            if (vehicle == null) return false;
            string name = method.Name;
            if (name == "OnPriorityPressed" && (args == null || args.Length < 2 || !Equals(args[1], true))) return false;
            byte kind = name == "Add" ? NetWorkOrders.Add : name == "Remove" ? NetWorkOrders.Remove
                : name == "AddMaxWorkers" ? NetWorkOrders.Fill : name == "RemoveAllWorkers" ? NetWorkOrders.Clear
                : name == "IncreaseMaxWorkers" ? NetWorkOrders.Increase : name == "DecreaseMaxWorkers" ? NetWorkOrders.Decrease : NetWorkOrders.Priority;
            bool shift = Flag(GameBridge.Member(panel, "_gameKeysController"), "IsShifPressed");
            if (kind == NetWorkOrders.Priority && shift)
            { Notice("车辆维修不支持批量优先级；请松开 Shift 后调整这项维修。"); return true; }
            int amount = kind == NetWorkOrders.Priority ? Convert.ToInt32(args[0]) : shift ? 10 : 1;
            if (kind == NetWorkOrders.Priority && amount > 0 && Flag(panel, "_isAlarm")) amount += 5;
            Route(new Intent { Kind = ArrangeWorkers, Key = Key(vehicle), Generation = Generation(vehicle, work), WorkKind = kind, Amount = amount });
            return true;
        }
        public static NetMessage Encode(Intent intent, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(CommandKind).U8(intent.Kind).Text(intent.Key)
                .I32(intent.Generation).I32(intent.GroupHandle).Bool(intent.Queued).U8(intent.WorkKind).I32(intent.Amount).Bool(intent.All).Build());
        }
        public static NetMessage ExecuteCommand(NetMessage command)
        {
            var reader = new NetReader(command.Payload); ushort id = reader.U16();
            try
            {
                if (reader.U8() != CommandKind) throw new InvalidOperationException("无效车辆指令");
                var intent = new Intent { Kind = reader.U8(), Key = reader.Text(), Generation = reader.I32(), GroupHandle = reader.I32(),
                    Queued = reader.Bool(), WorkKind = reader.U8(), Amount = reader.I32(), All = reader.Bool() };
                if (reader.HasMore()) throw new InvalidOperationException("车辆指令包含额外数据");
                string error = Execute(intent); return NetCmd.EncResult(id, error == null, error ?? "车辆操作已确认。");
            }
            catch (Exception e) { return NetCmd.EncResult(id, false, Detail(e)); }
        }
        public static string Execute(Intent intent)
        {
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能改变世界状态。";
            if (!Enabled() || Guest()) return "车辆操作只能由房主执行。";
            if (intent == null || intent.Kind < Start || intent.Kind > ArrangeWorkers || string.IsNullOrEmpty(intent.Key)
                || intent.Key.Length > 512 || intent.All) return "无效的车辆操作。";
            object vehicle = Find(intent.Key); if (vehicle == null) return "车辆不存在或已经离开当前地图。";
            string owner = OwnerOf(vehicle), mine = NetCoop.CurrentOwner;
            if (string.IsNullOrEmpty(mine) || owner != null && owner != mine
                || GameBridge.Member(vehicle, "Owner") != null && NetCoop.OwnerOfGroup(GameBridge.Member(vehicle, "Owner")) == null)
                return "车辆不属于你。";
            try
            {
                if (intent.Kind == Take) return TakeVehicle(intent, vehicle, mine);
                if (intent.Kind == Start) return StartRepair(vehicle, mine);
                object work = GameBridge.Member(vehicle, "RepairWork");
                if (owner != mine || work == null || Flag(work, "IsDone")) return "车辆没有属于你的维修任务。";
                if (intent.Generation <= 0 || intent.Generation != Generation(vehicle, work)) return "维修任务已经变化，请重新打开车辆面板。";
                if (intent.Kind == Cancel)
                {
                    if (!Flag(work, "CanCancel")) return "当前维修任务不能取消。";
                    try { Invoke(work, "DeleteWork"); }
                    catch (Exception e)
                    { if (ReferenceEquals(GameBridge.Member(vehicle, "RepairWork"), work)) throw; ModPackLog.Warn("vehicle repair cancelled; native presentation callback failed: " + Detail(e)); }
                    Jobs.Remove(intent.Key); Changed(vehicle); NetCoop.MarkDirty(); return null;
                }
                string result = Arrange(work, intent); if (result == null) Changed(vehicle); return result;
            }
            catch (Exception e) { return "车辆操作未完成：" + Detail(e); }
        }
        private static void Dismount(object handler, bool waiting)
        {
            // The passenger-aware build added an optional argument. Reflection still needs both.
            MethodInfo modern = Method(handler, "UnassignVehicle", 2);
            if (modern != null) modern.Invoke(handler, new object[] { waiting, false });
            else Invoke(handler, "UnassignVehicle", waiting);
        }
        private static List<object> RepairPassengers(object vehicle, HashSet<string> ids)
        {
            if (ids == null || ids.Count == 0) return null;
            var passengers = new List<object>(ids.Count);
            object controller = GameBridge.DeclaredField(vehicle.GetType(), "_squadsController")?.GetValue(vehicle);
            var squads = GameBridge.Member(controller, "Squads") as IEnumerable;
            if (squads != null) foreach (object squad in squads)
            {
                if (!GameBridge.Alive(squad) || !ids.Contains(Key(squad))) continue;
                object handler = GameBridge.Member(squad, "VehicleHandler");
                if (ReferenceEquals(GameBridge.Member(handler, "Vehicle"), vehicle) && Flag(handler, "CanExitVehicle"))
                    passengers.Add(squad);
            }
            return passengers;
        }
        private static string StartRepair(object vehicle, string owner)
        {
            string state = Convert.ToString(GameBridge.Member(vehicle, "VehicleState"));
            if (GameBridge.Member(vehicle, "RepairWork") != null || state != "Recovered" && state != "BrokenDown"
                || Flag(GameBridge.Member(vehicle, "Health"), "IsMax") || Flag(vehicle, "UnderCarWorkshop")
                || !Flag(vehicle, "IsDiscovered")) return "这辆车当前不能开始维修。";
            object position = GameBridge.Member(vehicle, "Position");
            Type grid = ReflectionUtil.FindType("Expedition.ExpeditionGrid");
            MethodInfo expedition = grid == null ? null : grid.GetMethod("IsOnExpedition", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Vector3) }, null);
            if (expedition != null && Equals(expedition.Invoke(null, new[] { position }), true)) return "远征地图内不能安排居民维修车辆。";
            object purse = NetEconomy.PurseFor(owner); if (purse == null) return "你的库房尚未就绪。";
            object oldGroup = GameBridge.Member(vehicle, "Owner"), handler = GameBridge.Member(oldGroup, "VehicleHandler");
            if (oldGroup != null && !Flag(handler, "CanExitVehicle")) return "小队当前不能离开车辆。";
            bool wasWaiting = ReferenceEquals(GameBridge.Member(handler, "VehicleWaiting"), vehicle);
            var passengerIds = GameBridge.Member(vehicle, "AdditionalSquadsIds") as HashSet<string>;
            var passengers = RepairPassengers(vehicle, passengerIds);
            if (passengers != null && passengers.Count != passengerIds.Count) return "乘车小队当前不能离开车辆。";
            if (Method(vehicle, "InitRepairWork", 1) == null || Method(vehicle, "AssignWorkers", 0) == null) return "原生车辆维修接口尚未就绪。";
            string key = Key(vehicle), previousOwner; bool retained = Owners.TryGetValue(key, out previousOwner);
            object previousPurse = GameBridge.DeclaredField(vehicle.GetType(), "_stockroomsController")?.GetValue(vehicle);
            if (NetEconomy.BindConsumer(vehicle, purse) == 0) return "车辆无法接入你的库房。";
            // Remember the seat before the native dismount intentionally clears Owner.
            Owners[key] = owner; NetCoop.MarkDirty();
            try
            {
                if (handler != null) Dismount(handler, false);
                if (GameBridge.Member(vehicle, "Owner") != null) throw new InvalidOperationException("小队未能离开车辆。");
                if (passengers != null)
                {
                    Invoke(vehicle, "UnassignPassengerSquads");
                    if (passengerIds.Count != 0) throw new InvalidOperationException("乘车小队未能离开车辆。");
                }
                Invoke(vehicle, "InitRepairWork", false);
                if (GameBridge.Member(vehicle, "RepairWork") == null || Convert.ToString(GameBridge.Member(vehicle, "VehicleState")) != "InRepair")
                    throw new InvalidOperationException("原生维修任务没有创建成功。");
            }
            catch (Exception e)
            {
                object work = GameBridge.Member(vehicle, "RepairWork");
                if (work == null || Convert.ToString(GameBridge.Member(vehicle, "VehicleState")) != "InRepair")
                {
                    if (work != null) { Invoke(work, "DeleteWork"); Set(vehicle, "_repairWork", null, false); }
                    if (previousPurse != null) NetEconomy.BindConsumer(vehicle, previousPurse);
                    if (retained) Owners[key] = previousOwner; else Owners.Remove(key);
                    NetCoop.MarkDirty();
                    if (oldGroup != null && GameBridge.Member(vehicle, "Owner") == null)
                    {
                        Invoke(handler, "AssignVehicle", vehicle, true);
                        if (wasWaiting) Dismount(handler, true);
                    }
                    if (passengers != null) foreach (object passenger in passengers)
                        if (!passengerIds.Contains(Key(passenger)) && !Equals(Invoke(vehicle, "TryBoardSquad", passenger), true))
                            return "维修未开始，乘车小队需要重新上车。";
                    return "维修未开始：" + Detail(e);
                }
                ModPackLog.Warn("vehicle repair started; native presentation callback failed: " + Detail(e));
            }
            object active = GameBridge.Member(vehicle, "RepairWork");
            NetEconomy.BindConsumer(active, purse); Generation(vehicle, active);
            try { Invoke(vehicle, "AssignWorkers"); }
            catch (Exception e) { ModPackLog.Warn("vehicle repair started; native worker assignment callback failed: " + Detail(e)); }
            Changed(vehicle);
            try { InvokeOptional(vehicle, "ShowInfoPanel"); }
            catch (Exception e) { ModPackLog.Warn("vehicle repair started; native panel callback failed: " + Detail(e)); }
            return null;
        }
        private static string TakeVehicle(Intent intent, object vehicle, string owner)
        {
            object group = NetHost.GroupByHandle(intent.GroupHandle);
            if (group == null || !NetCoop.OwnsSquad(owner, intent.GroupHandle)) return "小队不存在或不属于你。";
            if (GameBridge.Member(vehicle, "RepairWork") != null || Flag(vehicle, "UnderCarWorkshop") || !Flag(vehicle, "IsDiscovered")) return "这辆车当前不能使用。";
            Type type = ReflectionUtil.FindType("Gameplay.Units.Orders.TakeVehicleOrder");
            ConstructorInfo ctor = type == null ? null : type.GetConstructor(new[] { vehicle.GetType() });
            if (ctor == null) return "原生上车指令尚未就绪。";
            _executing++;
            try
            {
                object order = ctor.Invoke(new[] { vehicle }); string error = NetOrders.GiveNativeOrder(group, order, intent.Queued, false);
                if (error != null) ReleaseTakeOrder(order, vehicle); return error;
            }
            finally { _executing--; }
        }
        private static string Arrange(object work, Intent intent)
        {
            if (intent.WorkKind < NetWorkOrders.Add || intent.WorkKind > NetWorkOrders.Priority
                || (intent.WorkKind == NetWorkOrders.Priority ? intent.Amount < 0 || intent.Amount > 10 : intent.Amount != 1 && intent.Amount != 10))
                return "无效的维修工安排。";
            int maximum = Convert.ToInt32(GameBridge.Member(work, "MaxWorkers"));
            if (intent.WorkKind == NetWorkOrders.Add || intent.WorkKind == NetWorkOrders.Fill)
            {
                int count = (GameBridge.Member(work, "Workers") as ICollection).Count;
                int amount = intent.WorkKind == NetWorkOrders.Fill ? Math.Max(0, maximum - count) : intent.Amount;
                object controller = GameBridge.Resolve("Gameplay.Units.Workers.WorkSystem.WorkController");
                MethodInfo method = Method(controller, "AssignWorkers", 1); if (method == null) return "原生工人分配接口尚未就绪。";
                object signal = Activator.CreateInstance(method.GetParameters()[0].ParameterType, new object[] { work, amount, true }); method.Invoke(controller, new[] { signal });
            }
            else if (intent.WorkKind == NetWorkOrders.Clear) Invoke(work, "RemoveAllWorkers");
            else if (intent.WorkKind == NetWorkOrders.Remove)
            { for (int i = 0; i < intent.Amount && (GameBridge.Member(work, "Workers") as ICollection).Count > 0; i++) Invoke(work, "RemoveWorker"); }
            else if (intent.WorkKind == NetWorkOrders.Priority)
            {
                object controller = GameBridge.Resolve("Gameplay.Units.Workers.WorkSystem.WorkController");
                MethodInfo method = Method(controller, "OnPriorityChange", 1); if (method == null) return "原生工人优先级接口尚未就绪。";
                object signal = Activator.CreateInstance(method.GetParameters()[0].ParameterType, new object[] { work, intent.Amount, false });
                method.Invoke(controller, new[] { signal });
            }
            else
            {
                int initial = Convert.ToInt32(GameBridge.Member(work, "InitialMaxWorkers"));
                int target = intent.WorkKind == NetWorkOrders.Decrease ? Math.Max(0, maximum - intent.Amount) : Math.Min(initial, maximum + intent.Amount);
                Property(work, "MaxWorkers").SetValue(work, target, null);
            }
            NetCoop.MarkDirty(); return null;
        }
        private static int Generation(object vehicle, object work)
        {
            string key = Key(vehicle); if (key == null || work == null) return 0; Job job;
            if (!Guest() && (!Jobs.TryGetValue(key, out job) || !ReferenceEquals(job.Work.Target, work)))
            {
                if (_generation == int.MaxValue) throw new InvalidOperationException("维修任务代次已用尽");
                Jobs[key] = job = new Job { Work = new WeakReference(work), Generation = ++_generation };
            }
            return Jobs.TryGetValue(key, out job) && ReferenceEquals(job.Work.Target, work) ? job.Generation : 0;
        }
        private static List<object> Vehicles()
        {
            if (Snapshot != null) return Snapshot() ?? new List<object>();
            IEnumerable source = GameBridge.Member(GameBridge.Resolve("Controllers.VehiclesController"), "Vehicles") as IEnumerable;
            var result = new List<object>(); if (source != null) foreach (object vehicle in source) if (GameBridge.Alive(vehicle)) result.Add(vehicle);
            return result;
        }
        private static object Find(string key)
        {
            object found = null; foreach (object vehicle in Vehicles()) if (GameBridge.Alive(vehicle) && Key(vehicle) == key)
            { if (found != null) throw new InvalidOperationException("车辆稳定编号重复，操作已停止。"); found = vehicle; } return found;
        }
        internal static object FindForOrder(string key)
        {
            return string.IsNullOrEmpty(key) ? null : Find(key);
        }
        private static void Changed(object vehicle)
        { string key = Key(vehicle); Known.Add(key); Last.Remove(key); if (Publish != null) Publish(Pack(Describe(vehicle))); }

        private static State Describe(object vehicle)
        {
            if (!Guest()) BindOwnerConsumers(vehicle);
            string key = Key(vehicle); Type serialized = ReflectionUtil.FindType("VehicleSerialized");
            ConstructorInfo ctor = SnapshotConstructor(serialized, vehicle);
            if (string.IsNullOrEmpty(key) || ctor == null) throw new InvalidOperationException("原生车辆存储接口尚未就绪。");
            object group = GameBridge.Member(vehicle, "Owner"); int handle = 0; if (group != null) handle = NetHost.HandleOf(group);
            var state = new State { Key = key, Owner = OwnerOf(vehicle) ?? "", OwnerHandle = handle, VehicleJson = SerializeNativeVehicle(ctor.Invoke(SnapshotArguments(ctor, vehicle))) };
            if (System.Text.Encoding.UTF8.GetByteCount(state.VehicleJson) > 64000) throw new InvalidOperationException("单辆车原生状态超过传输上限。");
            object work = GameBridge.Member(vehicle, "RepairWork"); if (work == null || Flag(work, "IsDone")) { Jobs.Remove(key); return state; }
            var w = new WorkState { Generation = Generation(vehicle, work), Maximum = (int)Number(work, "MaxWorkers"), Initial = (int)Number(work, "InitialMaxWorkers"),
                Priority = (int)Number(work, "Priority"), Tired = Convert.ToInt32(Invoke(work, "GetTiredWorkersCount")), Progress = Number(work, "Progress"),
                Repairing = Number(work, "TimeRepairing"), RepairTime = Number(work, "TimeToRepair"), ResourceTime = Number(work, "CurrentResourceTime"),
                ConsumeTime = Number(work, "ConsumeResourceTime"), Previous = Number(work, "PreviousProgress"), HealthDiff = Number(work, "StartHealthDiff") };
            IEnumerable people = GameBridge.Member(work, "Workers") as IEnumerable; if (people != null) foreach (object person in people) w.People.Add(GameBridge.Member(person, "Id") as string);
            ReadLedger(work, "Cost", w.Remaining); ReadLedger(work, "StartingCost", w.Starting); ReadLedger(work, "UsedResources", w.Used);
            object container = GameBridge.Member(work, "ResourcesContainer");
            if (container != null) w.Resources = JsonConvert.SerializeObject(Invoke(container, "ConvertToResourceQuantityList"));
            state.Work = w; return state;
        }
        private static ConstructorInfo SnapshotConstructor(Type serialized, object vehicle)
        {
            if (serialized == null || vehicle == null) return null;
            ConstructorInfo single = null, current = null;
            foreach (ConstructorInfo candidate in serialized.GetConstructors(Instance))
            {
                ParameterInfo[] parameters = candidate.GetParameters();
                if (parameters.Length == 0 || !parameters[0].ParameterType.IsInstanceOfType(vehicle)) continue;
                if (parameters.Length == 1) single = candidate;
                else if (parameters.Length == 2 && parameters[1].ParameterType == typeof(bool)) current = candidate;
            }
            // The current game added includeCargo as an optional final parameter. Reflection
            // does not synthesize that optional argument, so call the two-argument form explicitly
            // and retain the one-argument fallback for 0.26.12.2.
            return current ?? single;
        }
        private static object[] SnapshotArguments(ConstructorInfo constructor, object vehicle)
        {
            ParameterInfo[] parameters = constructor.GetParameters();
            var arguments = new object[parameters.Length];
            arguments[0] = vehicle;
            for (int i = 1; i < parameters.Length; i++)
                arguments[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : ActivationDefault(parameters[i].ParameterType);
            return arguments;
        }
        private static object ActivationDefault(Type type)
        {
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
        private static void ReadLedger(object work, string member, Dictionary<string, int> into)
        { IDictionary ledger = GameBridge.Member(work, member) as IDictionary; if (ledger != null) foreach (DictionaryEntry entry in ledger) into.Add(entry.Key.ToString(), Convert.ToInt32(entry.Value)); }
        private static NetMessage Pack(State state)
        {
            var writer = new NetWriter().U8(1).Text(state.Key).Text(state.Owner).I32(state.OwnerHandle).Text(state.VehicleJson).Bool(state.Work != null);
            if (state.Work != null)
            {
                WorkState w = state.Work; writer.I32(w.Generation).I32(w.Maximum).I32(w.Initial).U8((byte)w.Priority).U16((ushort)w.Tired)
                    .F32(w.Progress).F32(w.Repairing).F32(w.RepairTime).F32(w.ResourceTime).F32(w.ConsumeTime).F32(w.Previous).F32(w.HealthDiff).Text(w.Resources);
                WriteLedger(writer, w.Remaining); WriteLedger(writer, w.Starting); WriteLedger(writer, w.Used);
                if (w.People.Count > MaximumWorkers) throw new InvalidOperationException("维修工人数超过支持上限");
                writer.U16((ushort)w.People.Count); foreach (string id in w.People) writer.Text(id);
            }
            return new NetMessage(StateMessage, writer.Build());
        }
        private static void WriteLedger(NetWriter writer, Dictionary<string, int> ledger)
        { if (ledger.Count > 256) throw new InvalidOperationException("维修资源种类过多"); writer.U16((ushort)ledger.Count); foreach (var pair in ledger) writer.Text(pair.Key).I32(pair.Value); }
        public static IEnumerable<NetMessage> BaselineStream()
        {
            yield return new NetMessage(StateMessage, new NetWriter().U8(0).Build());
            int slice = 0; foreach (object vehicle in Vehicles())
            {
                if (GameBridge.Alive(vehicle)) { if (!Guest()) Known.Add(Key(vehicle)); yield return Pack(Describe(vehicle)); }
                if (++slice == 128) { slice = 0; yield return null; }
            }
            yield return new NetMessage(StateMessage, new NetWriter().U8(2).Build());
        }
        internal static NetMessage FilterVision(NetMessage message, Func<NetAssetVision.Entry, bool> include)
        {
            if (message == null || message.Type != StateMessage) return message;
            var reader = new NetReader(message.Payload); byte op = reader.U8();
            if (op == 0 || op == 2) return message;
            NetAssetVision.Entry entry;
            if (op == 3)
            {
                string key = reader.Text();
                if (string.IsNullOrEmpty(key) || key.Length > 512 || reader.HasMore()) throw new InvalidOperationException("车辆删除状态无效");
                entry = new NetAssetVision.Entry { Channel = StateMessage, Key = key, Terminal = true, Message = message };
            }
            else
            {
                if (op != 1) throw new InvalidOperationException("未知车辆状态");
                State state = Read(reader); if (reader.HasMore()) throw new InvalidOperationException("车辆状态包含额外数据");
                entry = new NetAssetVision.Entry { Channel = StateMessage, Key = state.Key, Owner = state.Owner,
                    Generation = state.Work == null ? 0 : state.Work.Generation, Positions = new[] { state.Position }, Message = message };
            }
            return include(entry) ? message : null;
        }
        internal static bool VisionExists(string key) { return key != null && Known.Contains(key); }
        internal static void HideForVision(string key)
        {
            if (!Guest() || string.IsNullOrEmpty(key)) return;
            Motion motion; object vehicle = Motions.TryGetValue(key, out motion) ? motion.Vehicle.Target : null;
            if (!GameBridge.Alive(vehicle)) vehicle = Find(key);
            HideReplica(key, vehicle);
        }
        private static void HideReplica(string key, object vehicle)
        {
            _mirror++;
            try
            {
                if (GameBridge.Alive(vehicle))
                {
                    NetAssetVision.ClosePanels(GameBridge.Resolve("Controllers.InfoPanelController"), vehicle, GameBridge.Member(vehicle, "RepairWork"));
                    DestroyReplica(vehicle);
                }
                else ForgetReplica(key);
            }
            finally { _mirror--; }
        }
        internal static void ResetVision()
        {
            if (!Guest()) return;
            foreach (object vehicle in Vehicles())
                try { HideReplica(Key(vehicle), vehicle); } catch (Exception error) { ModPackLog.Warn("vehicle visibility cleanup: " + Detail(error)); }
            var keys = new HashSet<string>(Pending.Keys, StringComparer.Ordinal); keys.UnionWith(Owners.Keys); keys.UnionWith(Jobs.Keys); keys.UnionWith(Motions.Keys);
            foreach (string key in keys) ForgetReplica(key);
        }
        internal static void BeginVisionBaseline() { if (Enabled() && Guest()) BeginBaseline(true); }
        internal static void EndVisionBaseline() { if (Enabled() && Guest() && _visionBaseline) FinishBaseline(); }
        private static void BeginBaseline(bool vision)
        { Seen.Clear(); Pending.Clear(); PendingFailures.Clear(); PendingRetryAt.Clear(); Motions.Clear(); _pendingCursor = 0; _receivingBaseline = true; _visionBaseline = vision; }
        private static void FinishBaseline()
        {
            if (!_receivingBaseline) return;
            _mirror++;
            try
            {
                foreach (object vehicle in Vehicles()) if (!Seen.Contains(Key(vehicle)))
                { if (_visionBaseline) HideReplica(Key(vehicle), vehicle); else DestroyReplica(vehicle); }
                foreach (string key in new List<string>(Owners.Keys)) if (!Seen.Contains(key)) ForgetReplica(key);
            }
            finally { _mirror--; _receivingBaseline = _visionBaseline = false; Seen.Clear(); }
        }
        public static void Receive(NetMessage message)
        {
            if (!Enabled() || !Guest() || message == null || message.Type != StateMessage) return;
            var reader = new NetReader(message.Payload); byte op = reader.U8();
            if (op == 0 || op == 2)
            {
                if (reader.HasMore()) throw new InvalidOperationException("车辆基线标记包含额外数据");
                if (op == 0) BeginBaseline(false); else FinishBaseline();
                return;
            }
            if (op == 3)
            {
                string key = reader.Text(); if (string.IsNullOrEmpty(key) || key.Length > 512 || reader.HasMore()) throw new InvalidOperationException("车辆删除状态无效");
                object vehicle = Find(key); _mirror++; try { if (vehicle != null) DestroyReplica(vehicle); else ForgetReplica(key); } finally { _mirror--; }
                return;
            }
            if (op != 1) throw new InvalidOperationException("未知车辆状态");
            State state = Read(reader); if (reader.HasMore()) throw new InvalidOperationException("车辆状态包含额外数据");
            if (Pending.Count >= MaximumVehicles && !Pending.ContainsKey(state.Key)) throw new InvalidOperationException("车辆等待队列已满");
            if (_receivingBaseline) Seen.Add(state.Key); Pending[state.Key] = state;
            PendingFailures.Remove(state.Key);PendingRetryAt.Remove(state.Key);
            ApplyPendingState(state.Key);
        }
        private static State Read(NetReader reader)
        {
            var state = new State { Key = reader.Text(), Owner = reader.Text(), OwnerHandle = reader.I32(), VehicleJson = reader.Text() };
            if (string.IsNullOrEmpty(state.Key) || state.Key.Length > 512 || state.Owner.Length > 128 || state.OwnerHandle < 0) throw new InvalidOperationException("车辆身份无效");
            JObject native = JObject.Parse(state.VehicleJson);
            if ((string)native["Id"] != state.Key) throw new InvalidOperationException("车辆原生编号与传输编号不一致");
            JToken position = native["MapObject"] == null ? null : native["MapObject"]["Position"];
            if (position == null) throw new InvalidOperationException("车辆原生位置缺失");
            state.Position = position.ToObject<Vector3>();
            if (!Finite(state.Position.x) || !Finite(state.Position.y) || !Finite(state.Position.z)) throw new InvalidOperationException("车辆原生位置无效");
            if (!reader.Bool()) return state;
            var w = new WorkState { Generation = reader.I32(), Maximum = reader.I32(), Initial = reader.I32(), Priority = reader.U8(), Tired = reader.U16(),
                Progress = reader.F32(), Repairing = reader.F32(), RepairTime = reader.F32(), ResourceTime = reader.F32(), ConsumeTime = reader.F32(), Previous = reader.F32(), HealthDiff = reader.F32(), Resources = reader.Text() };
            if (w.Generation <= 0 || w.Maximum < 0 || w.Maximum > MaximumWorkers || w.Initial < 0 || w.Initial > MaximumWorkers || w.Priority > 10
                || !Finite(w.Progress) || w.Progress < 0f || w.Progress > 1f || !Finite(w.Repairing) || w.Repairing < 0f || !Finite(w.RepairTime) || w.RepairTime < 0f
                || !Finite(w.ResourceTime) || !Finite(w.ConsumeTime) || w.ConsumeTime < 0f || !Finite(w.Previous) || w.Previous < 0f || w.Previous > 1f
                || !Finite(w.HealthDiff) || w.HealthDiff < 0f || w.HealthDiff > 1f) throw new InvalidOperationException("车辆维修进度无效");
            ReadLedger(reader, w.Remaining); ReadLedger(reader, w.Starting); ReadLedger(reader, w.Used);
            foreach (var total in w.Starting)
            { int remaining, used; w.Remaining.TryGetValue(total.Key, out remaining); w.Used.TryGetValue(total.Key, out used); if ((long)remaining + used != total.Value) throw new InvalidOperationException("维修资源账本不一致"); }
            foreach (string key in w.Remaining.Keys) if (!w.Starting.ContainsKey(key)) throw new InvalidOperationException("维修资源总额缺失");
            foreach (string key in w.Used.Keys) if (!w.Starting.ContainsKey(key)) throw new InvalidOperationException("维修资源总额缺失");
            JArray.Parse(w.Resources); int count = reader.U16(); if (count > MaximumWorkers || w.Tired > count) throw new InvalidOperationException("维修工人数无效");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++) { string id = reader.Text(); if (string.IsNullOrEmpty(id) || id.Length > 256 || !ids.Add(id)) throw new InvalidOperationException("维修工身份无效"); w.People.Add(id); }
            state.Work = w; return state;
        }
        private static void ReadLedger(NetReader reader, Dictionary<string, int> ledger)
        {
            int count = reader.U16(); if (count > 256) throw new InvalidOperationException("维修资源种类过多");
            Type resource = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
            for (int i = 0; i < count; i++)
            {
                string id = reader.Text(); int amount = reader.I32();
                if (string.IsNullOrEmpty(id) || id.Length > 128 || amount < 0 || ledger.ContainsKey(id) || resource != null && (!Enum.IsDefined(resource, id) || id == "None")) throw new InvalidOperationException("维修资源账本无效");
                ledger.Add(id, amount);
            }
        }
        private static bool Apply(State state)
        {
            object vehicle = Find(state.Key); object controller = GameBridge.Resolve("Controllers.VehiclesController");
            Type serializedType = ReflectionUtil.FindType("VehicleSerialized"); if (serializedType == null || controller == null) return false;
            object native = JsonConvert.DeserializeObject(state.VehicleJson, serializedType, NativeVehicleJsonSettings);
            object owner = state.OwnerHandle == 0 ? null : NetGroups.ByHandle(state.OwnerHandle);
            if (state.OwnerHandle != 0 && owner == null) return false;
            _mirror++;
            try
            {
                if (vehicle == null)
                {
                    object factory = GameBridge.Member(controller, "_vehicleFactory"); MethodInfo create = Method(factory, "Create", 4); if (create == null) return false;
                    object map = GameBridge.Member(native, "MapObject"); object rotation = GameBridge.Member(map, "Rotation");
                    MethodInfo euler = typeof(Quaternion).GetMethod("Euler", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Vector3) }, null);
                    object q = euler == null ? (object)Quaternion.identity : euler.Invoke(null, new[] { rotation });
                    vehicle = create.Invoke(factory, new[] { (object)state.Key, GameBridge.Member(native, "VehicleType"), GameBridge.Member(map, "Position"), q });
                    if (!GameBridge.Alive(vehicle)) return false; Invoke(controller, "AddVehicle", vehicle);
                }
                if (Flag(native, "IsDiscovered") && !Flag(vehicle, "IsDiscovered")) Invoke(vehicle, "DiscoverVehicle");
                object work = GameBridge.Member(vehicle, "RepairWork");
                if (state.Work != null)
                {
                    if (!MirrorOwner(vehicle, owner, false)) return false;
                    var ids = GameBridge.Member(vehicle, "AdditionalSquadsIds") as HashSet<string>;
                    if (ids != null && ids.Count > 0)
                    {
                        Invoke(vehicle, "UnassignPassengerSquads");
                        if (ids.Count > 0) return false;
                    }
                }
                if (state.Work != null && (work == null || !Jobs.ContainsKey(state.Key) || Jobs[state.Key].Generation != state.Work.Generation))
                { if (work != null) RetireWork(work); Invoke(vehicle, "InitRepairWork", false); work = GameBridge.Member(vehicle, "RepairWork"); }
                else if (state.Work == null && work != null) { RetireWork(work); work = null; Jobs.Remove(state.Key); }
                if (state.Work == null && !MirrorOwner(vehicle, owner, Flag(native, "IsWaiting"))) return false;
                // Native AssignVehicle intentionally updates icons, hidden passengers,
                // lights and the movement mode. Reload authoritative vehicle quantities
                // afterwards; passenger ammo refill is suppressed only in that scope.
                // The native loading helper appends trunk crates, so clear its
                // existing replica contents before replaying a new full snapshot.
                InvokeOptional(GameBridge.Member(vehicle, "Trunk"), "Clear");
                Invoke(controller, "SetInfoToLoadedVehicle", vehicle, native);
                object nativeMap = GameBridge.Member(native, "MapObject"), nativeRotation = GameBridge.Member(nativeMap, "Rotation");
                Transform transform = GameBridge.Member(vehicle, "transform") as Transform;
                if (transform != null)
                {
                    object scale = GameBridge.Member(nativeMap, "Scale");
                    if (scale is Vector3) transform.localScale = (Vector3)scale;
                    if (nativeRotation is Vector3)
                    {
                        Vector3 angles = (Vector3)nativeRotation;
                        PropertyInfo rotation = transform.GetType().GetProperty("localRotation", Instance) ?? Property(transform, "rotation");
                        rotation.SetValue(transform, Quaternion.Euler(angles.x, angles.y, angles.z), null);
                    }
                }
                if (state.Owner.Length == 0) Owners.Remove(state.Key); else Owners[state.Key] = state.Owner;
                bool complete = true;
                if (state.Work != null)
                {
                    if (work == null) return false; WorkState w = state.Work;
                    ApplyLedger(work, "Cost", w.Remaining); ApplyLedger(work, "StartingCost", w.Starting); ApplyLedger(work, "UsedResources", w.Used);
                    Set(work, "_maxWorkers", w.Maximum, true); Set(work, "_initialMaxWorkers", w.Initial, true); Set(work, "_priority", w.Priority, true);
                    IList people = GameBridge.Member(work, "_workers") as IList; if (people == null) return false; people.Clear();
                    foreach (string id in w.People) { object person = NetUnits.Find(id); if (!GameBridge.Alive(person)) complete = false; else people.Add(person); }
                    foreach (var value in new[] { new object[] { "SetTimeRepairing", w.Repairing }, new object[] { "SetTimeToRepair", w.RepairTime },
                        new object[] { "SetCurrentResourceTime", w.ResourceTime }, new object[] { "SetConsumeResourceTime", w.ConsumeTime },
                        new object[] { "SetPreviousProgress", w.Previous }, new object[] { "SetStartHealthDiff", w.HealthDiff } }) Invoke(work, (string)value[0], value[1]);
                    object container = GameBridge.Member(work, "ResourcesContainer"); MethodInfo load = Method(container, "LoadResources", 1);
                    if (load != null) { Invoke(container, "Clear"); load.Invoke(container, new[] { JsonConvert.DeserializeObject(w.Resources, load.GetParameters()[0].ParameterType) }); }
                    Jobs[state.Key] = new Job { Work = new WeakReference(work), Generation = w.Generation, State = w };
                    Invoke(work, "SetProgress", w.Progress, false); Invoke(work, "UpdateDispatcher"); Invoke(work, "ForceResourcesUpdate"); RefreshPanels(work);
                }
                object pos = GameBridge.Member(nativeMap, "Position");
                if (pos is Vector3)
                {
                    Vector3 from = Position(vehicle), to = (Vector3)pos;
                    Motion current;
                    if (_receivingBaseline || Math.Abs(from.x - to.x) + Math.Abs(from.z - to.z) > 60f)
                    {
                        Motions.Remove(state.Key);
                        Move(vehicle, to);
                    }
                    else if (from.Equals(to)) Motions.Remove(state.Key);
                    else if (!Motions.TryGetValue(state.Key, out current) || !ReferenceEquals(current.Vehicle.Target, vehicle) || !current.To.Equals(to))
                        Motions[state.Key] = new Motion { Vehicle = new WeakReference(vehicle), From = from, To = to, At = Time.unscaledTime };
                }
                return complete;
            }
            finally { _mirror--; }
        }
        private static void DestroyReplica(object vehicle)
        { string key = Key(vehicle); DestroyingPrefix(vehicle); Invoke(vehicle, "DestroyVehicle"); ForgetReplica(key); }
        private static void ForgetReplica(string key)
        { if (key == null) return; Owners.Remove(key); Pending.Remove(key); PendingFailures.Remove(key); PendingRetryAt.Remove(key); Jobs.Remove(key); Motions.Remove(key); Last.Remove(key); Known.Remove(key); }
        private static bool MirrorOwner(object vehicle, object desired, bool waiting)
        {
            object current = GameBridge.Member(vehicle, "Owner");
            object currentHandler = GameBridge.Member(current, "VehicleHandler");
            object desiredHandler = GameBridge.Member(desired, "VehicleHandler");
            if (ReferenceEquals(current, desired) && (desired == null
                || ReferenceEquals(GameBridge.Member(desiredHandler, waiting ? "VehicleWaiting" : "Vehicle"), vehicle))) return true;
            _bindingVisuals++;
            try
            {
                if (currentHandler != null)
                {
                    Dismount(currentHandler, false);
                    if (GameBridge.Member(vehicle, "Owner") != null) return false;
                }
                else if (current != null) Invoke(vehicle, "AssignOwner", new object[] { null });
                if (desiredHandler != null)
                {
                    Invoke(desiredHandler, "AssignVehicle", vehicle, true);
                    if (!ReferenceEquals(GameBridge.Member(desiredHandler, "Vehicle"), vehicle)) return false;
                    if (waiting)
                    {
                        Dismount(desiredHandler, true);
                        if (!ReferenceEquals(GameBridge.Member(desiredHandler, "VehicleWaiting"), vehicle)) return false;
                    }
                }
                return ReferenceEquals(GameBridge.Member(vehicle, "Owner"), desired);
            }
            finally { _bindingVisuals--; }
        }
        private static void ApplyLedger(object work, string member, Dictionary<string, int> values)
        {
            IDictionary ledger = GameBridge.Member(work, member) as IDictionary; if (ledger == null) throw new InvalidOperationException("原生维修资源账本缺失");
            Type key = ledger.GetType().GetGenericArguments()[0]; ledger.Clear();
            foreach (var pair in values) ledger.Add(key.IsEnum ? Enum.Parse(key, pair.Key) : (object)pair.Key, pair.Value);
        }
        public static void Tick()
        {
            if (!Enabled()) return;
            if (Guest())
            {
                List<string> retired = null;
                foreach (var pair in Motions)
                {
                    Motion m = pair.Value; object vehicle = m.Vehicle.Target;
                    if (GameBridge.Alive(vehicle))
                    {
                        float f = (Time.unscaledTime - m.At) / .25f;
                        if (f >= 0f && f < 1f)
                        {
                            if (f > 0f) Move(vehicle, new Vector3(m.From.x + (m.To.x - m.From.x) * f, m.From.y + (m.To.y - m.From.y) * f, m.From.z + (m.To.z - m.From.z) * f));
                            continue;
                        }
                        Move(vehicle, m.To);
                    }
                    if (retired == null) retired = new List<string>();
                    retired.Add(pair.Key);
                }
                if (retired != null) foreach (string key in retired) Motions.Remove(key);
                if (Pending.Count == 0) return;
                var pending = new List<string>(Pending.Keys);
                if (_pendingCursor >= pending.Count) _pendingCursor = 0;
                int pendingBudget = Math.Min(16, pending.Count);
                while (pendingBudget-- > 0)
                {
                    string key = pending[_pendingCursor++];
                    if (_pendingCursor == pending.Count) _pendingCursor = 0;
                    float retryAt;if(PendingRetryAt.TryGetValue(key,out retryAt)&&Time.unscaledTime<retryAt)continue;
                    ApplyPendingState(key);
                }
                return;
            }
            if (Time.unscaledTime < _nextTick) return; _nextTick = Time.unscaledTime + .25f;
            List<object> vehicles = Vehicles(); if (vehicles.Count > MaximumVehicles) throw new InvalidOperationException("车辆数量超过支持上限");
            float now = Time.unscaledTime;
            Fleet.Clear(); Seen.Clear();
            foreach (object vehicle in vehicles)
                if (GameBridge.Alive(vehicle))
                {
                    string key = Key(vehicle);
                    if (string.IsNullOrEmpty(key) || !Seen.Add(key)) continue;
                    VehicleWatch watch;
                    if (!Watches.TryGetValue(key, out watch) || !ReferenceEquals(watch.Vehicle, vehicle))
                    {
                        if (watch != null) watch.Detach();
                        Watches[key] = watch = new VehicleWatch(vehicle, key);
                    }
                    watch.Polled = false;
                    Fleet.Add(watch);
                }
            Known.ExceptWith(Seen);
            foreach (string key in Known)
            {
                VehicleWatch watch;
                if (Watches.TryGetValue(key, out watch)) { watch.Detach(); Watches.Remove(key); }
                if (Publish != null) Publish(new NetMessage(StateMessage, new NetWriter().U8(3).Text(key).Build()));
                Owners.Remove(key); Jobs.Remove(key); Last.Remove(key); NetCoop.MarkDirty();
            }
            Known.Clear(); Known.UnionWith(Seen); Seen.Clear();
            float frameMs = FrameBudget.SmoothedFrameMs;
            int budget = frameMs > 25f ? 8 : frameMs <= 0f || frameMs > 12f ? 16 : frameMs > 8f ? 32 : 64;
            int polled = 0, priorityLimit = budget * 3 / 4;
            // A health event outranks persistent damage. Keep a quarter of each slice for all other vehicles.
            for (int pass = 0; pass < 2 && polled < priorityLimit; pass++)
            {
                for (int i = 0; i < Fleet.Count && polled < priorityLimit; i++)
                {
                    if (_priorityCursor >= Fleet.Count) _priorityCursor = 0;
                    VehicleWatch watch = Fleet[_priorityCursor++];
                    if (watch.Polled) continue;
                    if (pass == 0 ? !watch.Dirty : !watch.Damaged && watch.RecentUntil <= now
                        && !NetAssetVision.VehicleVisibleToPeer(watch.Key)) continue;
                    watch.Poll(now); polled++;
                }
            }
            for (int i = 0; i < Fleet.Count && polled < budget; i++)
            {
                if (_cursor >= Fleet.Count) _cursor = 0;
                VehicleWatch watch = Fleet[_cursor++];
                if (watch.Polled) continue;
                watch.Poll(now); polled++;
            }
        }
        private static bool ApplyPendingState(string key)
        {
            State state;if(!Pending.TryGetValue(key,out state))return false;
            try
            {
                if(Apply(state)){Pending.Remove(key);PendingFailures.Remove(key);PendingRetryAt.Remove(key);return true;}
                return false;
            }
            catch(Exception error)
            {
                int count;PendingFailures.TryGetValue(key,out count);count++;
                if(count>=PendingFailureLimit)
                {
                    Pending.Remove(key);PendingFailures.Remove(key);PendingRetryAt.Remove(key);
                    ModPackLog.Warn("vehicle repair mirror dropped after "+PendingFailureLimit+" failures | key="+key+" | "+Detail(error));
                }
                else
                {
                    PendingFailures[key]=count;PendingRetryAt[key]=Time.unscaledTime+(count==1?.5f:2f);
                    ModPackLog.Warn("vehicle repair mirror retained for retry: "+key+" ("+Detail(error)+")");
                }
                return false;
            }
        }
        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
        private static Vector3 Position(object target) { object value = GameBridge.Member(target, "Position"); return value is Vector3 ? (Vector3)value : Vector3.zero; }
        private static void Move(object vehicle, Vector3 position)
        {
            object movement = GameBridge.Member(vehicle, "Movement"); MethodInfo set = Method(movement, "SetPosition", 2);
            if (set != null) set.Invoke(movement, new object[] { position, true });
            // SetPosition only changes Movement._position. The guest suppresses Vehicle.CustomUpdate,
            // which normally copies that position to the model and moves the seated group.
            Transform transform = GameBridge.Member(vehicle, "transform") as Transform;
            if (transform != null) transform.position = position;
            object group = GameBridge.Member(vehicle, "Owner");
            if (group != null && !Flag(vehicle, "IsWaiting")) InvokeOptional(GameBridge.Member(group, "Movement"), "UpdateGroupPosition", position);
        }
        private static MethodInfo Method(object target, string name, int count)
        { return target == null ? null : GameBridge.Method(target.GetType(), name, count); }
        private static object Invoke(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); if (method == null) throw new MissingMethodException(name); return method.Invoke(target, args); }
        private static object InvokeOptional(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); return method == null ? null : method.Invoke(target, args); }
        private static PropertyInfo Property(object target, string name)
        { PropertyInfo property = target == null ? null : GameBridge.Prop(target.GetType(), name); if (property == null) throw new MissingMemberException(name); return property; }
        private static bool Set(object target, string name, object value, bool required)
        {
            if (target != null) for (Type type = target.GetType(); type != null; type = type.BaseType)
            { FieldInfo field = type.GetField(name, Instance | BindingFlags.DeclaredOnly); if (field != null) { field.SetValue(target, value); return true; } }
            if (required) throw new MissingFieldException(name); return false;
        }
        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
        private static string Detail(Exception error) { return (error is TargetInvocationException && error.InnerException != null ? error.InnerException : error).Message; }
    }
}
