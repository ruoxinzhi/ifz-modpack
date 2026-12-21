using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Host-authoritative electricity introduced in 0.26.12.15. The native grid
    /// simulation runs on the host; guests receive native-compatible settings,
    /// topology and the resulting production/consumption values.
    /// </summary>
    public static partial class NetPower
    {
        public const byte CommandKind = 36, StateMessage = 36;
        public const byte SetEnergySource = 1, SetPowerPlantResource = 2,
            ClaimStreetlight = 3, SetStreetlightEnabled = 4, SetLivingEnergySource = 5;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.power";
        private const int MaximumStates = 16384, BatchSize = 24, ChunkCharacters = 24000;
        private const int PendingPerTick = 32, PendingFailureLimit = 3, MissingProbeLimit = 10;
        private const float PendingInterval = .25f;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<string, State> Last = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Dictionary<string, LinkedListNode<PendingState>> PendingStates =
            new Dictionary<string, LinkedListNode<PendingState>>(StringComparer.Ordinal);
        private static readonly LinkedList<PendingState> RetryOrder = new LinkedList<PendingState>();
        private static float _pendingRetryAt;
        private static GraphAssembly _assembly;
        private static readonly HashSet<string> SweepSeen = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Projection Standalone = new Projection();
        private static readonly Dictionary<string, UnityEngine.Vector3> LightPositions =
            new Dictionary<string, UnityEngine.Vector3>(StringComparer.Ordinal);
        private static int _mirror, _guestEpoch;
        private static int _stateCursor, _graphFailures, _graphProbes;
        private static float _clock, _lastGraphAt, _graphRetryAt;
        private static Graph _guestGraph, _pendingGraph;
        private static string _graphFailure;
        private static readonly HashSet<string> MissingGraphKeys = new HashSet<string>(StringComparer.Ordinal);

        public static Func<bool> Active, GuestMode, CanSend;
        public static Func<string> MySeat;
        public static Action<Intent> Submit;
        public static Action<NetMessage> Publish;
        public static Action<string> Say;

        public sealed class Intent
        {
            public byte Kind;
            public string Key = "", Value = "";
            public bool All;
        }
        internal sealed class State
        {
            public string Key = "", Owner = "", Resource = "";
            public int Energy = -1, LivingEnergy = -1;
            public float Production, Consumption;
            public bool Assigned, Streetlight, Claimed, Enabled;
        }
        private sealed class PendingState
        {
            public State Sample;
            public int Failures, Misses;
            public float RetryAt;
        }

        private sealed class Subjects
        {
            public Dictionary<string, object> Structures, Lights;
            private IDictionary _city;
            private bool _cityResolved;
            public object Resolve(State state)
            {
                object result;
                if (state.Streetlight)
                {
                    if (Lights == null) Lights = StreetlightIndex();
                    return Lights.TryGetValue(state.Key, out result) ? result : null;
                }
                if (Structures != null && Structures.TryGetValue(state.Key, out result)) return result;
                // A building's state can arrive before it appears in the ownership roster.
                long id;
                if (long.TryParse(state.Key, out id))
                {
                    if (!_cityResolved) { _city = CityBuildings(); _cityResolved = true; }
                    result = CityBuilding(_city, id, state.Key);
                    if (result != null) return result;
                }
                if (Structures == null)
                {
                    Structures = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (object item in PowerStructures())
                    {
                        string key = Key(item);
                        if (!string.IsNullOrEmpty(key)) Structures[key] = item;
                    }
                }
                return Structures.TryGetValue(state.Key, out result) ? result : null;
            }
        }
        public sealed class Grid
        {
            public bool Local;
            public List<string> Poles = new List<string>();
            public List<string> Providers = new List<string>();
            public List<string> Consumers = new List<string>();
        }
        public sealed class Link
        {
            public string PoleA = "", PoleB = "", Consumer = "";
        }
        public sealed class Graph
        {
            public List<Grid> Grids = new List<Grid>();
            public List<Link> Links = new List<Link>();
        }
        internal sealed class Projection
        {
            internal readonly Dictionary<string, State> Sent = new Dictionary<string, State>(StringComparer.Ordinal);
            internal Graph Published;
            internal int Epoch;
            internal void Clear() { Sent.Clear(); Published = null; Epoch = 0; }
        }
        private sealed class GraphAssembly
        {
            public byte Kind;
            public int Epoch, Total, Next;
            public readonly StringBuilder Text = new StringBuilder();
        }

        private static bool Enabled() { return Active != null && Active(); }
        private static bool Guest() { return GuestMode != null && GuestMode(); }
        private static bool Supported()
        {
            return ReflectionUtil.FindOptionalType("PowerGridsController") != null
                && ReflectionUtil.FindOptionalType("MapEssentials.MapObjects.Electricity.ElectricController") != null;
        }
        private static string Text(object target, string member)
        { return GameBridge.Member(target, member) as string ?? ""; }
        private static float Number(object target, string member)
        { return Convert.ToSingle(GameBridge.Member(target, member) ?? 0f); }
        private static bool Flag(object target, string member)
        { return Equals(GameBridge.Member(target, member), true); }
        private static void Notice(string message) { if (Say != null) Say(message); }
        private static string Key(object structure)
        {
            if (structure == null) return null;
            try { return InvokeOptional(structure, "GetId") as string; }
            catch (Exception) { return null; }
        }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId);
            if (!Supported()) return 0;
            int count = 0;
            count += Hook("EnergySourceContainer", "SetCurrentEnergySource", 1, "EnergySourcePrefix");
            count += Hook("LivingEnergySourceContainer", "SetEnergySource", 1, "LivingEnergySourcePrefix");
            // Save loading, host execution and guest replay all use the work setter.
            count += Hook("UI.InfoPanels.NestedUIElements.PowerPlantPanel", "SelectResource", 1, "PowerPlantResourcePrefix");
            count += Hook("UI.InfoPanels.NestedUIElements.StreetlightSourceContainer",
                "SetElectricityEnabled", 1, "StreetlightEnabledPrefix");
            count += Hook("Gameplay.ObjectOnMap.StreetlightStructure", "MarkAsClaimedByPlayer", 0, "StreetlightClaimPrefix");
            count += Hook("Gameplay.Production.PowerPlantWork", "CustomUpdate", 0, "PowerPlantUpdatePrefix");
            count += Hook("PowerGridData", "RecalculateEnergyGrid", 0, "RecalculatePrefix");
            Type plant = ReflectionUtil.FindOptionalType("Gameplay.Production.PowerPlantWork");
            MethodInfo execute = Method(plant, "Execute", 1);
            if (execute != null && execute.ReturnType.IsEnum
                && Enum.IsDefined(execute.ReturnType, "InProgress"))
            {
                MethodInfo prefix = typeof(NetPower).GetMethod("PowerPlantExecutePrefix").MakeGenericMethod(execute.ReturnType);
                Harmony.Patch(execute, new HarmonyMethod(prefix), null);
                count++;
            }
            return count;
        }

        private static int Hook(string typeName, string name, int arity, string prefix)
        {
            Type type = ReflectionUtil.FindType(typeName);
            MethodInfo method = Method(type, name, arity);
            if (method == null || method.IsAbstract) return 0;
            Harmony.Patch(method, new HarmonyMethod(typeof(NetPower).GetMethod(prefix)), null);
            return 1;
        }

        public static void RemoveAll()
        {
            Harmony.UnpatchAll(HarmonyId);
            Reset();
            Active = GuestMode = CanSend = null; MySeat = null; Submit = null; Publish = null; Say = null;
        }

        public static void Reset()
        {
            ResetTransport();
            _mirror = 0;
        }

        public static void ResetTransport()
        {
            ResetReplica();
            SweepSeen.Clear();
            Standalone.Clear(); LightPositions.Clear(); _clock = _lastGraphAt = 0f;
            _stateCursor = 0;
        }

        private static void ResetReplica()
        {
            Last.Clear(); PendingStates.Clear(); RetryOrder.Clear(); _assembly = null;
            _pendingRetryAt = 0f; _pendingGraph = _guestGraph = null; _guestEpoch = 0;
            _graphFailure = null; MissingGraphKeys.Clear();
            _graphFailures = _graphProbes = 0; _graphRetryAt = 0f;
        }

        public static NetMessage Encode(Intent intent, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(CommandKind)
                .U8(intent.Kind).Text(intent.Key).Text(intent.Value).Bool(intent.All).Build());
        }

        public static NetMessage ExecuteCommand(NetMessage command)
        {
            var reader = new NetReader(command.Payload);
            ushort id = reader.U16();
            try
            {
                if (reader.U8() != CommandKind) throw new InvalidOperationException("无效的电力指令");
                var intent = new Intent { Kind = reader.U8(), Key = reader.Text(), Value = reader.Text(), All = reader.Bool() };
                if (reader.HasMore()) throw new InvalidOperationException("电力指令包含额外数据");
                string error = Execute(intent);
                return NetCmd.EncResult(id, error == null, error ?? "电力操作已确认。");
            }
            catch (Exception error) { return NetCmd.EncResult(id, false, Detail(error)); }
        }

        public static string Execute(Intent intent)
        {
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能改变世界状态。";
            if (!Enabled() || !Supported() || Guest()) return "电力操作只能由房主执行。";
            if (intent == null || intent.Kind < SetEnergySource || intent.Kind > SetLivingEnergySource
                || string.IsNullOrEmpty(intent.Key) || intent.Key.Length > 512
                || intent.Value == null || intent.Value.Length > 128) return "无效的电力操作。";
            string owner = NetCoop.CurrentOwner;
            if (string.IsNullOrEmpty(owner)) owner = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(owner)) return "没有有效的玩家身份。";
            try
            {
                switch (intent.Kind)
                {
                    case SetEnergySource: return ExecuteEnergy(intent, owner);
                    case SetPowerPlantResource: return ExecutePowerPlant(intent, owner);
                    case ClaimStreetlight: return ExecuteClaimStreetlight(intent, owner);
                    case SetStreetlightEnabled: return ExecuteStreetlightEnabled(intent, owner);
                    case SetLivingEnergySource: return ExecuteLivingEnergy(intent, owner);
                    default: return "无效的电力操作。";
                }
            }
            catch (Exception error) { return "电力操作失败：" + Detail(error); }
        }

        private static string ExecuteEnergy(Intent intent, string owner)
        {
            object source = FindStructure(intent.Key);
            if (source == null || NetCoop.OwnerOfStructure(source) != owner)
                return "建筑不存在或不属于你。";
            Type energyType = ReflectionUtil.FindOptionalType("EnergySourceType");
            if (energyType == null || !Enum.IsDefined(energyType, intent.Value)) return "无效的能源类型。";
            object selected = Enum.Parse(energyType, intent.Value);
            string draft = Text(GameBridge.Member(source, "Draft"), "Id");
            bool buildingGroup = intent.All
                && (source.GetType().Name == "Building"
                    || GameBridge.Member(source, "LivingQuartersElectricityHandler") != null);
            int applied = 0;
            foreach (object structure in PowerStructures())
            {
                if (!ReferenceEquals(structure, source))
                {
                    if (!intent.All || NetCoop.OwnerOfStructure(structure) != owner
                        || structure.GetType() != source.GetType()
                        || Text(GameBridge.Member(structure, "Draft"), "Id") != draft) continue;
                }
                object work = EnergyWork(structure);
                PropertyInfo property = SelectedEnergyProperty(work);
                if (property != null && property.GetSetMethod(true) != null)
                {
                    try { InvokeOptional(work, "MarkToForceUpdateWithNewEnergyType"); } catch (Exception) { }
                    property.SetValue(work, selected, null);
                    applied++;
                }
                object living = buildingGroup ? GameBridge.Member(structure, "LivingQuartersElectricityHandler") : null;
                MethodInfo setLiving = Method(living, "SetLivingQuartersEnergySourceType", 1);
                if (setLiving != null && setLiving.GetParameters()[0].ParameterType == energyType)
                {
                    setLiving.Invoke(living, new[] { selected });
                    applied++;
                }
            }
            return applied == 0 ? "这项建筑没有可切换的能源来源。" : null;
        }

        private static string ExecutePowerPlant(Intent intent, string owner)
        {
            object structure = FindStructure(intent.Key);
            if (structure == null || NetCoop.OwnerOfStructure(structure) != owner)
                return "电厂不存在或不属于你。";
            object work = GameBridge.Member(structure, "PowerPlantWork");
            MethodInfo method = Method(work, "SetSelectedResourceType", 1);
            if (work == null || method == null || !method.GetParameters()[0].ParameterType.IsEnum)
                return "这座建筑不是可切换燃料的电厂。";
            Type type = method.GetParameters()[0].ParameterType;
            if (!Enum.IsDefined(type, intent.Value)) return "电厂不使用这种资源。";
            object resource = Enum.Parse(type, intent.Value);
            method.Invoke(work, new[] { resource });
            return Equals(GameBridge.Member(work, "SelectedResourceType"), resource) ? null : "电厂不使用这种资源。";
        }

        private static string ExecuteLivingEnergy(Intent intent, string owner)
        {
            object source = FindStructure(intent.Key);
            if (source == null || NetCoop.OwnerOfStructure(source) != owner)
                return "住宅不存在或不属于你。";
            Type energyType = ReflectionUtil.FindOptionalType("EnergySourceType");
            if (energyType == null || !Enum.IsDefined(energyType, intent.Value)) return "无效的能源类型。";
            object selected = Enum.Parse(energyType, intent.Value);
            string draft = Text(GameBridge.Member(source, "Draft"), "Id");
            int applied = 0;
            foreach (object structure in PowerStructures())
            {
                if (!ReferenceEquals(structure, source))
                {
                    if (!intent.All || NetCoop.OwnerOfStructure(structure) != owner
                        || structure.GetType() != source.GetType()
                        || Text(GameBridge.Member(structure, "Draft"), "Id") != draft) continue;
                }
                object living = GameBridge.Member(structure, "LivingQuartersElectricityHandler");
                MethodInfo set = Method(living, "SetLivingQuartersEnergySourceType", 1);
                if (set == null || set.GetParameters()[0].ParameterType != energyType) continue;
                set.Invoke(living, new[] { selected });
                applied++;
            }
            return applied == 0 ? "这栋住宅没有可切换的照明能源。" : null;
        }

        private static string ExecuteClaimStreetlight(Intent intent, string owner)
        {
            object streetlight = FindStreetlight(intent.Key);
            object structure = streetlight == null ? null : GameBridge.Member(streetlight, "StructureObject");
            if (streetlight == null || structure == null) return "路灯不存在。";
            string key = StreetlightKey(structure);
            string current = NetCoop.IndexedStructureOwner(key);
            if (!string.IsNullOrEmpty(current) && current != owner) return "这盏路灯属于另一位玩家。";
            _mirror++;
            try
            {
                if (!TryClaimLight(structure)) return "路灯正被区域作业占用，暂时无法认领。";
            }
            finally { _mirror--; }
            if (!NetCoop.BindStructureKey(key, owner)) return "无法登记路灯归属。";
            return null;
        }

        private static bool TryClaimLight(object structure)
        {
            if (Flag(structure, "IsClaimedByPlayer")) return true;
            Invoke(structure, "MarkAsClaimedByPlayer");
            return Flag(structure, "IsClaimedByPlayer");
        }

        private static string ExecuteStreetlightEnabled(Intent intent, string owner)
        {
            object selected = FindStreetlight(intent.Key);
            object structure = selected == null ? null : GameBridge.Member(selected, "StructureObject");
            if (structure == null) return "路灯不存在。";
            bool enabled;
            if (intent.Value == "1" || intent.Value == "0") enabled = intent.Value == "1";
            else if (!bool.TryParse(intent.Value, out enabled)) return "路灯开关状态无效。";
            int changed = 0;
            foreach (object streetlight in Streetlights())
            {
                object candidate = GameBridge.Member(streetlight, "StructureObject");
                if (candidate == null) continue;
                if (!intent.All && !ReferenceEquals(candidate, structure)) continue;
                if (intent.All && Flag(streetlight, "IsInAreaWork")) continue;
                if (!Flag(candidate, "IsClaimedByPlayer") || Flag(candidate, "IsDeconstructing")) continue;
                string key = StreetlightKey(candidate);
                string current = NetCoop.IndexedStructureOwner(key);
                if (string.IsNullOrEmpty(current) || current != owner) continue;
                Invoke(candidate, "SetElectricityEnabled", enabled);
                RequestGridUpdate(candidate);
                changed++;
            }
            return changed == 0 ? "没有可更新的路灯。" : null;
        }

        private static void RequestGridUpdate(object consumer)
        {
            object controller = GameBridge.Resolve("PowerGridsController");
            MethodInfo connected = Method(controller, "TryGetConnectedGridByConsumer", 2);
            MethodInfo update = Method(controller, "RequestEnergyGridUpdateByConsumer", 1);
            if (connected == null || update == null) return;
            object[] args = { consumer, null };
            if (!Equals(connected.Invoke(controller, args), true) || args[1] == null) return;
            update.Invoke(controller, new[] { args[1] });
        }

        public static bool EnergySourcePrefix(object __instance, object __0)
        {
            if (!Enabled() || !Supported() || _mirror > 0) return true;
            object structure = GameBridge.Member(__instance, "_structure");
            string key = Key(structure);
            if (string.IsNullOrEmpty(key)) return true;
            object keys = GameBridge.Member(__instance, "_gameKeysController");
            var intent = new Intent
            {
                Kind = SetEnergySource, Key = key, Value = __0 == null ? "" : __0.ToString(),
                All = Flag(keys, "IsShifPressed")
            };
            Route(intent, structure);
            if (!Guest())
            {
                object work = EnergyWork(structure);
                if (work != null) InvokeOptional(__instance, "UpdateUI", work);
            }
            return false;
        }

        public static bool PowerPlantResourcePrefix(object __instance, object __0)
        {
            if (!Enabled() || !Supported() || _mirror > 0) return true;
            object structure = GameBridge.Member(__instance, "_building");
            string key = Key(structure);
            if (string.IsNullOrEmpty(key)) return true;
            Route(new Intent { Kind = SetPowerPlantResource, Key = key, Value = __0 == null ? "" : __0.ToString() }, structure);
            return false;
        }

        public static bool LivingEnergySourcePrefix(object __instance, object __0)
        {
            if (!Enabled() || !Supported() || _mirror > 0) return true;
            object structure = GameBridge.Member(__instance, "_structure");
            string key = Key(structure);
            if (string.IsNullOrEmpty(key)) return true;
            object keys = GameBridge.Member(__instance, "_gameKeysController");
            Route(new Intent
            {
                Kind = SetLivingEnergySource, Key = key, Value = __0 == null ? "" : __0.ToString(),
                All = Flag(keys, "IsShifPressed")
            }, structure);
            if (!Guest()) InvokeOptional(__instance, "UpdateUI");
            return false;
        }

        public static bool StreetlightEnabledPrefix(object __instance, bool __0)
        {
            if (!Enabled() || !Supported() || _mirror > 0) return true;
            object structure = GameBridge.Member(__instance, "_streetlightStructure");
            object gameKeys = GameBridge.Member(__instance, "_gameKeysController");
            string key = StreetlightKey(structure);
            if (string.IsNullOrEmpty(key)) return true;
            Route(new Intent
            {
                Kind = SetStreetlightEnabled, Key = key, Value = __0 ? "1" : "0",
                All = Flag(gameKeys, "IsShifPressed")
            }, structure);
            if (!Guest()) InvokeOptional(__instance, "UpdateUI");
            return false;
        }

        public static bool StreetlightClaimPrefix(object __instance)
        {
            if (!Enabled() || !Supported() || _mirror > 0 || GameplayPersistence.NativeLoadInProgress) return true;
            string key = StreetlightKey(__instance);
            if (string.IsNullOrEmpty(key)) return true;
            Route(new Intent { Kind = ClaimStreetlight, Key = key }, __instance);
            return false;
        }

        public static bool PowerPlantUpdatePrefix()
        {
            return !Enabled() || !Supported() || !Guest() || _mirror > 0;
        }

        public static bool PowerPlantExecutePrefix<T>(ref T __result)
        {
            if (!Enabled() || !Supported() || !Guest() || _mirror > 0) return true;
            __result = (T)Enum.Parse(typeof(T), "InProgress");
            return false;
        }

        public static bool RecalculatePrefix()
        {
            return !Enabled() || !Supported() || !Guest() || _mirror > 0;
        }

        private static void Route(Intent intent, object subject)
        {
            if (Guest())
            {
                if (CanSend == null || !CanSend() || Submit == null)
                { Notice("世界尚未同步，电力操作没有发出。"); return; }
                Submit(intent);
                return;
            }
            string keep = NetCoop.CurrentOwner;
            string owner = string.IsNullOrEmpty(keep) && MySeat != null ? MySeat() : keep;
            if (string.IsNullOrEmpty(owner)) { Notice("没有有效的玩家身份。"); return; }
            try { NetCoop.Enter(owner); string error = Execute(intent); if (error != null) Notice(error); }
            finally { NetCoop.Enter(keep); }
        }

        // --------------------------------------------------------------- state

        public static IEnumerable<NetMessage> BaselineStream(string owner = null)
        {
            if (!Enabled() || !Supported() || Guest()) yield break;
            if (owner != null && (!NetVision.Active || owner.Length == 0)) yield break;
            Projection peer = owner == null ? Standalone : NetVision.PowerFor(owner);
            peer.Clear();
            yield return new NetMessage(StateMessage, new NetWriter().U8(0).Build());
            List<State> states = CaptureStates();
            if (owner == null) foreach (State state in states) peer.Sent[state.Key] = state;
            else states.RemoveAll(state => !Visible(owner, state.Key, state.Owner));
            foreach (NetMessage packet in Pack(states)) { yield return packet; yield return null; }
            foreach (NetMessage packet in GraphPackets(owner, peer, CaptureGraph())) yield return packet;
            yield return new NetMessage(StateMessage, new NetWriter().U8(3).Build());
        }

        private static bool Visible(string observer, string key, string owner = null)
        {
            if (observer == null) return true;
            string current = NetCoop.IndexedStructureOwner(key);
            if (owner != null && !string.IsNullOrEmpty(current) && owner != current) return false;
            if (NetVision.Shared(observer, current ?? owner)) return true;
            UnityEngine.Vector3 point;
            return LightPositions.TryGetValue(key, out point)
                ? NetVision.CanSee(observer, point.x, point.z) : NetVision.CanSeeStructure(observer, key);
        }

        internal static NetMessage FilterFor(string owner, NetMessage message, Projection peer)
        {
            if (message.Payload.Length == 0) return null;
            var reader = new NetReader(message.Payload);
            byte kind = reader.U8();
            if (kind == 0 || kind == 3)
            {
                if (reader.HasMore()) return null;
                if (kind == 0) peer.Clear();
                return message;
            }
            if (kind == 2 || kind == 5) return message.Recipient == owner ? message : null;
            if (kind == 4)
            {
                string key = reader.Text();
                return !reader.HasMore() && peer.Sent.Remove(key) ? message : null;
            }
            if (kind != 1) return null;
            List<State> states = ReadStates(reader);
            int total = states.Count;
            states.RemoveAll(state => !Visible(owner, state.Key, state.Owner));
            if (states.Count == 0) return null;
            foreach (State state in states) peer.Sent[state.Key] = state;
            return states.Count == total ? message : Pack(states)[0];
        }

        public static void Tick()
        {
            if (!Enabled() || !Supported()) return;
            if (Guest())
            {
                ApplyPending();
                RetryGraph();
                return;
            }
            if (Publish == null) return;
            _clock += UnityEngine.Time.unscaledDeltaTime;
            if (_clock < 0.25f) return;
            _clock = 0f;
            IReadOnlyList<object> structures = NetStructureOrders.PowerCandidates();
            IList streetlights = StreetlightList();
            int total = structures.Count + (streetlights == null ? 0 : streetlights.Count);
            if (total == 0) _stateCursor = 0;
            else if (_stateCursor >= total) { _stateCursor = 0; SweepSeen.Clear(); }
            int budget = Math.Min(256, total - _stateCursor);
            var samples = new List<State>(budget);
            for (int index = 0; index < budget; index++)
            {
                int position = _stateCursor++;
                if (_stateCursor >= total) _stateCursor = 0;
                State state = position < structures.Count
                    ? DescribeStructure(structures[position])
                    : DescribeStreetlight(streetlights[position - structures.Count]);
                if (state == null) continue;
                if (!SweepSeen.Add(state.Key)) continue;
                samples.Add(state);
                Last[state.Key] = state;
            }
            bool sweepDone = total == 0 || _stateCursor == 0;
            float now = UnityEngine.Time.unscaledTime;
            Graph graph = null;
            if ((sweepDone && now - _lastGraphAt >= 1f) || now - _lastGraphAt >= 5f)
            {
                _lastGraphAt = now;
                graph = CaptureGraph();
            }
            if (NetVision.Active)
            {
                foreach (NetRoom.Entry entry in NetRoom.Snapshot)
                {
                    // A loading seat will get a fresh projection, never a diff from a different seat's baseline.
                    if (string.IsNullOrEmpty(entry.Owner) || !entry.Session.Active || !entry.Session.WorldSynchronized) continue;
                    SendChanges(entry.Owner, NetVision.PowerFor(entry.Owner), samples, sweepDone, graph, entry.Session.SendTo);
                }
            }
            else if (NetRoom.Count == 0) SendChanges(null, Standalone, samples, sweepDone, graph, Publish);
            if (sweepDone)
            {
                var removed = new List<string>();
                foreach (string key in Last.Keys) if (!SweepSeen.Contains(key)) removed.Add(key);
                foreach (string key in removed)
                {
                    ForgetPowerKey(key);
                    Last.Remove(key);
                    LightPositions.Remove(key);
                }
                SweepSeen.Clear();
            }
        }

        private static void SendChanges(string owner, Projection peer, List<State> samples, bool sweepDone,
            Graph graph, Action<NetMessage> send)
        {
            var changed = new List<State>();
            var removed = new List<string>();
            foreach (State state in samples)
            {
                State previous;
                bool sent = peer.Sent.TryGetValue(state.Key, out previous);
                if (!Visible(owner, state.Key, state.Owner))
                {
                    if (sent) removed.Add(state.Key);
                    continue;
                }
                if (!sent || Changed(state, previous)) changed.Add(state);
            }
            if (sweepDone)
                foreach (string key in peer.Sent.Keys) if (!SweepSeen.Contains(key)) removed.Add(key);
            foreach (string key in removed)
            {
                send(new NetMessage(StateMessage, new NetWriter().U8(4).Text(key).Build()));
                if (owner == null) peer.Sent.Remove(key);
            }
            foreach (NetMessage message in Pack(changed)) send(message);
            if (owner == null) foreach (State state in changed) peer.Sent[state.Key] = state;
            if (graph != null) foreach (NetMessage packet in GraphPackets(owner, peer, graph)) send(packet);
        }

        private static List<State> CaptureStates()
        {
            var states = new List<State>();
            foreach (object structure in PowerStructures())
            {
                State state = DescribeStructure(structure);
                if (state != null) states.Add(state);
            }
            foreach (object streetlight in Streetlights())
            {
                State state = DescribeStreetlight(streetlight);
                if (state != null) states.Add(state);
            }
            states.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
            return states;
        }

        private static State DescribeStructure(object structure)
        {
            try
            {
                if (!GameBridge.Alive(structure)) return null;
                string key = Key(structure);
                string owner = NetCoop.OwnerOfStructure(structure);
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner)) return null;
                object work = EnergyWork(structure);
                PropertyInfo energy = SelectedEnergyProperty(work);
                object plant = GameBridge.Member(structure, "PowerPlantWork");
                object energyWork = plant ?? work;
                PropertyInfo resource = energyWork == null ? null
                    : energyWork.GetType().GetProperty("SelectedResourceType", Instance);
                bool provider = HasMethod(structure, "GetCurrentElectricProduction", 0);
                bool consumer = HasMember(structure, "AssignedToPowerGrid");
                object living = GameBridge.Member(structure, "LivingQuartersElectricityHandler");
                PropertyInfo livingEnergy = living == null ? null
                    : living.GetType().GetProperty("LivingQuartersEnergySourceType", Instance);
                if (energy == null && livingEnergy == null && resource == null && !provider && !consumer) return null;
                return new State
                {
                    Key = key, Owner = owner,
                    Energy = energy == null ? -1 : Convert.ToInt32(energy.GetValue(work, null)),
                    LivingEnergy = livingEnergy == null ? -1 : Convert.ToInt32(livingEnergy.GetValue(living, null)),
                    Resource = resource == null ? "" : Convert.ToString(resource.GetValue(energyWork, null)),
                    Production = provider ? Convert.ToSingle(Invoke(structure, "GetCurrentElectricProduction")) : 0f,
                    Assigned = consumer && Flag(structure, "AssignedToPowerGrid"),
                    Consumption = consumer ? Number(structure, "CurrentElectricConsumption") : 0f
                };
            }
            catch (Exception error)
            {
                ModPackLog.VerboseInfo("power state skipped: " + (error.InnerException ?? error).Message);
                return null;
            }
        }

        private static State DescribeStreetlight(object streetlight)
        {
            try
            {
                if (!GameBridge.Alive(streetlight)) return null;
                object structure = GameBridge.Member(streetlight, "StructureObject");
                if (structure == null || !Flag(structure, "IsClaimedByPlayer")) return null;
                string key = StreetlightKey(structure);
                if (string.IsNullOrEmpty(key)) return null;
                object position = GameBridge.Member(structure, "Position");
                if (position is UnityEngine.Vector3) LightPositions[key] = (UnityEngine.Vector3)position;
                else LightPositions.Remove(key);
                string owner = NetCoop.IndexedStructureOwner(key);
                if (string.IsNullOrEmpty(owner))
                {
                    owner = NetBases.HostSeat;
                    if (string.IsNullOrEmpty(owner) && MySeat != null) owner = MySeat();
                    if (string.IsNullOrEmpty(owner)) owner = "p0";
                    NetCoop.BindStructureKey(key, owner);
                }
                return new State
                {
                    Key = key, Owner = owner, Streetlight = true, Claimed = true,
                    Enabled = Flag(structure, "ElectricityEnabled"),
                    Assigned = Flag(structure, "AssignedToPowerGrid"),
                    Consumption = Number(structure, "CurrentElectricConsumption")
                };
            }
            catch (Exception error)
            {
                ModPackLog.VerboseInfo("streetlight state skipped: " + (error.InnerException ?? error).Message);
                return null;
            }
        }

        private static bool Changed(State left, State right)
        {
            return left.Owner != right.Owner || left.Energy != right.Energy || left.Resource != right.Resource
                || left.LivingEnergy != right.LivingEnergy
                || Math.Abs(left.Production - right.Production) >= .001f || left.Assigned != right.Assigned
                || Math.Abs(left.Consumption - right.Consumption) >= .001f
                || left.Streetlight != right.Streetlight || left.Claimed != right.Claimed || left.Enabled != right.Enabled;
        }

        private static List<NetMessage> Pack(List<State> states)
        {
            var packets = new List<NetMessage>(); var bodies = new List<byte[]>();
            foreach (State state in states)
            {
                byte[] body = EncodeState(state);
                if (body.Length + 2 >= NetLink.MaxFrameBytes)
                    throw new InvalidOperationException("电力状态超过传输帧上限");
                if (bodies.Count == BatchSize) { packets.Add(Packet(bodies)); bodies.Clear(); }
                bodies.Add(body);
            }
            if (bodies.Count > 0) packets.Add(Packet(bodies));
            return packets;
        }

        private static NetMessage Packet(List<byte[]> bodies)
        {
            using (var stream = new System.IO.MemoryStream())
            using (var binary = new System.IO.BinaryWriter(stream))
            {
                foreach (byte[] body in bodies) binary.Write(body);
                binary.Flush();
                byte[] packed = stream.ToArray();
                // NetWriter cannot append an arbitrary block, so build the envelope here.
                var result = new byte[2 + packed.Length];
                result[0] = 1; result[1] = (byte)bodies.Count;
                Array.Copy(packed, 0, result, 2, packed.Length);
                return new NetMessage(StateMessage, result);
            }
        }

        private static byte[] EncodeState(State state)
        {
            return new NetWriter().Text(state.Key).Text(state.Owner).U8((byte)(state.Energy + 1))
                .U8((byte)(state.LivingEnergy + 1)).Text(state.Resource).F32(state.Production).Bool(state.Assigned).F32(state.Consumption)
                .Bool(state.Streetlight).Bool(state.Claimed).Bool(state.Enabled).Build();
        }

        private static State DecodeState(NetReader reader)
        {
            var state = new State
            {
                Key = reader.Text(), Owner = reader.Text(), Energy = reader.U8() - 1,
                LivingEnergy = reader.U8() - 1,
                Resource = reader.Text(), Production = reader.F32(), Assigned = reader.Bool(),
                Consumption = reader.F32(), Streetlight = reader.Bool(), Claimed = reader.Bool(),
                Enabled = reader.Bool()
            };
            if (string.IsNullOrEmpty(state.Key) || state.Key.Length > 512
                || string.IsNullOrEmpty(state.Owner) || state.Owner.Length > 128
                || state.Energy < -1 || state.Energy > 3 || state.LivingEnergy < -1 || state.LivingEnergy > 3
                || state.Resource.Length > 128
                || !Finite(state.Production) || state.Production < 0f
                || !Finite(state.Consumption) || state.Consumption < 0f)
                throw new InvalidOperationException("无效的电力状态");
            return state;
        }

        public static void Receive(NetMessage message)
        {
            if (message == null || message.Type != StateMessage || message.Payload == null
                || message.Payload.Length == 0 || message.Payload.Length > NetLink.MaxFrameBytes)
                throw new InvalidOperationException("无效的电力状态消息");
            var reader = new NetReader(message.Payload);
            byte kind = reader.U8();
            if (kind == 0)
            {
                if (reader.HasMore()) throw new InvalidOperationException("电力基线标记含有多余数据");
                ResetReplica();
                return;
            }
            if (kind == 3)
            {
                if (reader.HasMore() || _assembly != null || _guestGraph == null)
                    throw new InvalidOperationException("电力基线不完整");
                return;
            }
            if (kind == 4)
            {
                string key = reader.Text();
                if (string.IsNullOrEmpty(key) || reader.HasMore()) throw new InvalidOperationException("电力删除状态无效");
                ForgetPowerKey(key);
                Last.Remove(key); RemovePending(key); return;
            }
            if (kind == 2 || kind == 5)
            {
                ReceiveGraph(kind, reader);
                return;
            }
            if (kind != 1) throw new InvalidOperationException("未知电力状态类型");
            List<State> states = ReadStates(reader);
            int total = Last.Count + PendingStates.Count;
            foreach (State state in states)
                if (!Last.ContainsKey(state.Key) && !PendingStates.ContainsKey(state.Key) && ++total > MaximumStates)
                    throw new InvalidOperationException("电力状态超过同步上限");
            var subjects = new Subjects();
            foreach (State state in states)
            {
                LinkedListNode<PendingState> node;
                if (PendingStates.TryGetValue(state.Key, out node))
                {
                    node.Value.Sample = state;
                    if (node.Value.Failures > 0 && UnityEngine.Time.unscaledTime < node.Value.RetryAt) continue;
                    if (node.List == null) RetryOrder.AddLast(node);
                    node.Value.Misses = 0;
                }
                else
                {
                    Last.Remove(state.Key);
                    node = RetryOrder.AddLast(new PendingState { Sample = state });
                    PendingStates.Add(state.Key, node);
                }
                TryApply(node, subjects);
            }
        }

        private static List<State> ReadStates(NetReader reader)
        {
            int count = reader.U8();
            if (count == 0 || count > BatchSize) throw new InvalidOperationException("电力状态数量无效");
            var states = new List<State>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                State state = DecodeState(reader);
                if (!keys.Add(state.Key)) throw new InvalidOperationException("电力状态编号重复");
                states.Add(state);
            }
            if (reader.HasMore()) throw new InvalidOperationException("电力状态包含多余数据");
            return states;
        }

        private static void RemovePending(string key)
        {
            LinkedListNode<PendingState> node;
            if (!PendingStates.TryGetValue(key, out node)) return;
            if (node.List != null) RetryOrder.Remove(node);
            PendingStates.Remove(key);
        }

        private static void TryApply(LinkedListNode<PendingState> node, Subjects subjects)
        {
            PendingState pending = node.Value;
            State state = pending.Sample;
            try
            {
                if (!ApplyState(state, subjects))
                {
                    if (++pending.Misses >= MissingProbeLimit) RetryOrder.Remove(node);
                    else pending.RetryAt = UnityEngine.Time.unscaledTime + Math.Min(2f, PendingInterval * pending.Misses);
                    return;
                }
                Last[state.Key] = state;
                RemovePending(state.Key);
                StructureReady(state.Key);
            }
            catch (Exception error)
            {
                if (++pending.Failures >= PendingFailureLimit)
                {
                    RemovePending(state.Key);
                    ModPackLog.Warn("power state mirror dropped after " + pending.Failures + " failures: " + Detail(error));
                }
                else pending.RetryAt = UnityEngine.Time.unscaledTime + PendingInterval * pending.Failures;
            }
        }

        private static void ApplyPending()
        {
            float now = UnityEngine.Time.unscaledTime;
            if (RetryOrder.Count == 0 || now < _pendingRetryAt) return;
            _pendingRetryAt = now + PendingInterval;
            int budget = Math.Min(PendingPerTick, RetryOrder.Count);
            var subjects = new Subjects();
            while (budget-- > 0 && RetryOrder.Count > 0)
            {
                LinkedListNode<PendingState> node = RetryOrder.First;
                RetryOrder.RemoveFirst();
                RetryOrder.AddLast(node);
                if (now >= node.Value.RetryAt) TryApply(node, subjects);
            }
        }

        private static bool ApplyState(State state, Subjects subjects)
        {
            object subject = subjects.Resolve(state);
            if (subject == null) return false;
            object structure = state.Streetlight ? GameBridge.Member(subject, "StructureObject") : subject;
            if (structure == null) return false;
            _mirror++;
            try
            {
                if (state.Streetlight)
                {
                    if (state.Claimed && !TryClaimLight(structure)) return false;
                    NetCoop.BindStructureKey(state.Key, state.Owner);
                    if (Flag(structure, "ElectricityEnabled") != state.Enabled)
                    {
                        Invoke(structure, "SetElectricityEnabled", state.Enabled);
                        RefreshStreetlightPanels(structure);
                    }
                    return ApplyGridValues(structure, state);
                }
                // BuildingCompleteState creates the work and lighting modules after the shell.
                // Never acknowledge a partial write: unchanged host samples won't be resent.
                object work = state.Energy >= 0 ? EnergyWork(structure) : null;
                PropertyInfo energy = SelectedEnergyProperty(work);
                object plant = GameBridge.Member(structure, "PowerPlantWork");
                object living = state.LivingEnergy >= 0 ? GameBridge.Member(structure, "LivingQuartersElectricityHandler") : null;
                if (state.Energy >= 0 && (energy == null || energy.GetSetMethod(true) == null)
                    || state.Resource.Length != 0 && plant == null
                    || state.LivingEnergy >= 0 && living == null) return false;
                NetCoop.BindStructureKey(state.Key, state.Owner);
                if (state.Energy >= 0)
                {
                    object selected = Enum.ToObject(energy.PropertyType, state.Energy);
                    if (!Equals(energy.GetValue(work, null), selected))
                    {
                        try { InvokeOptional(work, "MarkToForceUpdateWithNewEnergyType"); } catch (Exception) { }
                        energy.SetValue(work, selected, null);
                        RefreshEnergyPanels(structure, work);
                    }
                }
                if (state.Resource.Length != 0)
                {
                    MethodInfo select = Method(plant, "SetSelectedResourceType", 1);
                    if (select == null) return false;
                    Type type = select.GetParameters()[0].ParameterType;
                    if (!type.IsEnum || !Enum.IsDefined(type, state.Resource)) throw new InvalidOperationException("电厂燃料无效");
                    object resource = Enum.Parse(type, state.Resource);
                    if (!Equals(GameBridge.Member(plant, "SelectedResourceType"), resource))
                    {
                        select.Invoke(plant, new[] { resource });
                        if (!Equals(GameBridge.Member(plant, "SelectedResourceType"), resource)) return false;
                    }
                }
                if (state.LivingEnergy >= 0)
                {
                    PropertyInfo currentLiving = living.GetType().GetProperty("LivingQuartersEnergySourceType", Instance);
                    MethodInfo setLiving = Method(living, "SetLivingQuartersEnergySourceType", 1);
                    if (currentLiving == null || setLiving == null) return false;
                    object selected = Enum.ToObject(currentLiving.PropertyType, state.LivingEnergy);
                    if (!Equals(currentLiving.GetValue(living, null), selected))
                    {
                        setLiving.Invoke(living, new[] { selected });
                        RefreshLivingEnergyPanels(structure);
                    }
                }
                object provider = HasMethod(plant, "SetCurrentElectricityProduction", 1) ? plant : structure;
                if (HasMethod(provider, "SetCurrentElectricityProduction", 1))
                {
                    object current = HasMethod(provider, "GetCurrentElectricProduction", 0)
                        ? Invoke(provider, "GetCurrentElectricProduction") : null;
                    if (current == null || Math.Abs(Convert.ToSingle(current) - state.Production) >= .0001f)
                        Invoke(provider, "SetCurrentElectricityProduction", state.Production);
                }
                return ApplyGridValues(structure, state);
            }
            finally { _mirror--; }
        }

        private static bool ApplyGridValues(object structure, State state)
        {
            // Only the explicit IElectricConsumer implementation switches the lamp itself
            // and clamps consumption to zero while its construction is unfinished.
            Type target = structure.GetType();
            if (state.Streetlight) target = target.GetInterface("IElectricConsumer");
            MethodInfo assign = Method(target, "SetAssignedToPowerGrid", 1);
            MethodInfo consume = Method(target, "SetCurrentElectricConsumption", 1);
            if (state.Streetlight && (assign == null || consume == null)) return false;
            object assigned = GameBridge.Member(structure, "AssignedToPowerGrid");
            if (assign != null && !Equals(assigned, state.Assigned))
                assign.Invoke(structure, new object[] { state.Assigned });
            object consumption = GameBridge.Member(structure, "CurrentElectricConsumption");
            if (consume != null && (consumption == null || Math.Abs(Convert.ToSingle(consumption) - state.Consumption) >= .0001f))
            {
                consume.Invoke(structure, new object[] { state.Consumption });
                if (state.Streetlight && Math.Abs(Number(structure, "CurrentElectricConsumption") - state.Consumption) >= .0001f)
                    return false;
            }
            return true;
        }

        private static void RefreshEnergyPanels(object structure, object work)
        {
            Type panel = ReflectionUtil.FindOptionalType("EnergySourceContainer");
            Type unity = ReflectionUtil.FindType("UnityEngine.Object");
            MethodInfo find = unity == null ? null : unity.GetMethod("FindObjectsOfType",
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            if (panel == null || find == null || work == null) return;
            try
            {
                IEnumerable found = find.Invoke(null, new object[] { panel }) as IEnumerable;
                if (found == null) return;
                foreach (object container in found)
                    if (ReferenceEquals(GameBridge.Member(container, "_structure"), structure))
                        InvokeOptional(container, "UpdateUI", work);
            }
            catch (Exception) { }
        }

        private static void RefreshStreetlightPanels(object structure)
        {
            Type panel = ReflectionUtil.FindOptionalType(
                "UI.InfoPanels.NestedUIElements.StreetlightSourceContainer");
            Type unity = ReflectionUtil.FindType("UnityEngine.Object");
            MethodInfo find = unity == null ? null : unity.GetMethod("FindObjectsOfType",
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            if (panel == null || find == null) return;
            try
            {
                IEnumerable found = find.Invoke(null, new object[] { panel }) as IEnumerable;
                if (found == null) return;
                foreach (object container in found)
                    if (ReferenceEquals(GameBridge.Member(container, "_streetlightStructure"), structure))
                        InvokeOptional(container, "UpdateUI");
            }
            catch (Exception) { }
        }

        private static void RefreshLivingEnergyPanels(object structure)
        {
            Type panel = ReflectionUtil.FindOptionalType("LivingEnergySourceContainer");
            Type unity = ReflectionUtil.FindType("UnityEngine.Object");
            MethodInfo find = unity == null ? null : unity.GetMethod("FindObjectsOfType",
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            if (panel == null || find == null) return;
            try
            {
                IEnumerable found = find.Invoke(null, new object[] { panel }) as IEnumerable;
                if (found == null) return;
                foreach (object container in found)
                    if (ReferenceEquals(GameBridge.Member(container, "_structure"), structure))
                        InvokeOptional(container, "UpdateUI");
            }
            catch (Exception) { }
        }

        // --------------------------------------------------------------- graph

        private static Graph CaptureGraph()
        {
            var result = new Graph();
            object controller = GameBridge.Resolve("PowerGridsController");
            IEnumerable grids = GameBridge.Member(controller, "PowerGrids") as IEnumerable;
            if (grids != null)
            {
                foreach (object value in grids)
                {
                    if (value == null) continue;
                    var grid = new Grid { Local = Flag(value, "IsLocalConnection") };
                    AddKeys(GameBridge.Member(value, "ConnectedElectricPoles") as IEnumerable, grid.Poles, false);
                    AddKeys(GameBridge.Member(value, "Providers") as IEnumerable, grid.Providers, true);
                    AddKeys(GameBridge.Member(value, "PotentialConsumers") as IEnumerable, grid.Consumers, false);
                    grid.Poles.Sort(StringComparer.Ordinal); grid.Providers.Sort(StringComparer.Ordinal);
                    grid.Consumers.Sort(StringComparer.Ordinal);
                    if (grid.Poles.Count > 0 || grid.Providers.Count > 0 || grid.Consumers.Count > 0)
                        result.Grids.Add(grid);
                }
            }
            result.Grids.Sort(CompareGrids);
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            object electric = router == null ? null : GameBridge.Member(router, "ElectricController");
            IEnumerable connections = electric == null ? null : GameBridge.Member(electric, "Connections") as IEnumerable;
            if (connections != null)
            {
                foreach (object connection in connections)
                {
                    if (connection == null) continue;
                    object a = GameBridge.Member(connection, "PoleA");
                    object b = GameBridge.Member(connection, "PoleB");
                    object consumer = GameBridge.Member(connection, "Consumer");
                    string ak = GraphKey(a), bk = GraphKey(b), ck = GraphKey(consumer);
                    if (string.IsNullOrEmpty(ak) || (string.IsNullOrEmpty(bk) && string.IsNullOrEmpty(ck))) continue;
                    result.Links.Add(new Link { PoleA = ak ?? "", PoleB = bk ?? "", Consumer = ck ?? "" });
                }
            }
            result.Links.Sort(CompareLinks);
            return result;
        }

        private static void AddKeys(IEnumerable values, List<string> keys, bool provider)
        {
            if (values == null) return;
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (object value in values)
            {
                object structure = provider ? GameBridge.Member(value, "ProviderStructure") : value;
                if (!GameBridge.Alive(structure)) continue;
                string key = GraphKey(structure);
                if (!string.IsNullOrEmpty(key) && known.Add(key)) keys.Add(key);
            }
        }

        private static string GraphKey(object structure)
        {
            if (structure == null) return null;
            string key = Key(structure);
            if (structure.GetType().Name == "StreetlightStructure")
                return StreetlightKey(structure);
            return key;
        }

        internal static void StructureReady(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            LinkedListNode<PendingState> node;
            if (PendingStates.TryGetValue(key, out node) && node.Value.Failures == 0)
            {
                node.Value.Misses = 0; node.Value.RetryAt = 0f;
                if (node.List == null) RetryOrder.AddLast(node);
            }
            if (_pendingGraph != null && MissingGraphKeys.Contains(key)) _graphRetryAt = 0f;
        }

        private static void RetryGraph()
        {
            if (_pendingGraph == null) return;
            float now = UnityEngine.Time.unscaledTime;
            if (now < _graphRetryAt) return;
            try
            {
                var structures = PowerStructureIndex(_pendingGraph);
                var streetlights = StreetlightIndex();
                if (MissingGraphKeys.Count > 0 && !MissingGraphKeys.Overlaps(structures.Keys)
                    && !MissingGraphKeys.Overlaps(streetlights.Keys))
                {
                    // Native building recovery has a limited polling window. Beyond it, only
                    // the arrival of a missing key (or a newer graph) can wake this projection.
                    _graphRetryAt = ++_graphProbes >= MissingProbeLimit ? float.PositiveInfinity : now + 1f;
                    return;
                }
                MissingGraphKeys.Clear();
                if (!ApplyGraph(_pendingGraph, structures, streetlights)) throw new InvalidOperationException(_graphFailure);
                if (MissingGraphKeys.Count > 0) _graphRetryAt = now + 1f;
                else { _pendingGraph = null; _graphRetryAt = 0f; }
                _graphFailures = _graphProbes = 0;
            }
            catch (Exception error)
            {
                _graphFailures++;
                MissingGraphKeys.Clear();
                _graphFailure = (error.InnerException ?? error).ToString();
                if (_graphFailures >= 3)
                {
                    ModPackLog.Warn("power graph mirror dropped after 3 failures: " + (error.InnerException ?? error));
                    _pendingGraph = null;
                    _graphFailures = 0;
                    _graphRetryAt = 0f;
                }
                else _graphRetryAt = now + 0.5f;
            }
        }

        private static bool ApplyGraph(Graph graph, Dictionary<string, object> structures,
            Dictionary<string, object> streetlights)
        {
            _graphFailure = null;
            var availableGrids = new List<Grid>();
            foreach (Grid grid in graph.Grids)
            {
                var available = new Grid { Local = grid.Local };
                foreach (string key in grid.Poles)
                    if (structures.ContainsKey(key) && IsPole(structures[key])) available.Poles.Add(key);
                    else MissingGraphKeys.Add(key);
                foreach (string key in grid.Providers)
                    if (structures.ContainsKey(key)) available.Providers.Add(key);
                    else MissingGraphKeys.Add(key);
                foreach (string key in grid.Consumers)
                    if (structures.ContainsKey(key) || streetlights.ContainsKey(key)) available.Consumers.Add(key);
                    else MissingGraphKeys.Add(key);
                if (available.Poles.Count > 0 || available.Providers.Count > 0 || available.Consumers.Count > 0)
                    availableGrids.Add(available);
            }
            var availableLinks = new List<Link>();
            foreach (Link link in graph.Links)
            {
                if (!structures.ContainsKey(link.PoleA)) { MissingGraphKeys.Add(link.PoleA); continue; }
                if (!string.IsNullOrEmpty(link.PoleB) && !structures.ContainsKey(link.PoleB))
                {
                    MissingGraphKeys.Add(link.PoleB);
                    continue;
                }
                if (!string.IsNullOrEmpty(link.Consumer) && !structures.ContainsKey(link.Consumer)
                    && !streetlights.ContainsKey(link.Consumer))
                {
                    MissingGraphKeys.Add(link.Consumer);
                    continue;
                }
                availableLinks.Add(link);
            }
            Type gridType = ReflectionUtil.FindOptionalType("PowerGridSerialized");
            Type serializedStructure = ReflectionUtil.FindOptionalType("StructureSerialized");
            Type serializedStreetlight = ReflectionUtil.FindOptionalType("SerializedStreetlight");
            object controller = GameBridge.Resolve("PowerGridsController");
            if (gridType == null || serializedStructure == null || controller == null)
                return DeferGraph("serialization types or controller missing");
            ConstructorInfo structureCreate = serializedStructure.GetConstructor(new[] { typeof(string), typeof(Type) });
            if (structureCreate == null) return DeferGraph("StructureSerialized(string, Type) missing");
            Type gridListType = typeof(List<>).MakeGenericType(gridType);
            IList serializedGrids = (IList)Activator.CreateInstance(gridListType);
            foreach (Grid source in availableGrids)
            {
                object native = Activator.CreateInstance(gridType);
                SetProperty(native, "IsLocalConnection", source.Local);
                IList poles = (IList)GameBridge.Member(native, "ElectricPoleIds");
                foreach (string key in source.Poles) poles.Add(key);
                IList providers = (IList)GameBridge.Member(native, "Providers");
                foreach (string key in source.Providers)
                    providers.Add(structureCreate.Invoke(new object[] { key, structures[key].GetType() }));
                IList consumers = (IList)GameBridge.Member(native, "Consumers");
                foreach (string key in source.Consumers)
                {
                    object subject;
                    string id = key;
                    if (streetlights.TryGetValue(key, out subject))
                    {
                        id = key.Substring("streetlight:".Length);
                        subject = GameBridge.Member(subject, "StructureObject");
                    }
                    else if (structures.TryGetValue(key, out subject)) { }
                    else return DeferGraph("consumer type unresolved: " + key);
                    consumers.Add(structureCreate.Invoke(new object[] { id, subject.GetType() }));
                }
                serializedGrids.Add(native);
            }
            object claimedStreetlights = null;
            if (serializedStreetlight != null)
            {
                Type listType = typeof(List<>).MakeGenericType(serializedStreetlight);
                claimedStreetlights = Activator.CreateInstance(listType);
                ConstructorInfo createStreetlight = serializedStreetlight.GetConstructor(
                    new[] { typeof(long), typeof(bool) });
                if (createStreetlight != null)
                    foreach (State state in Last.Values)
                    {
                        if (!state.Streetlight || !state.Claimed) continue;
                        long id;
                        if (long.TryParse(state.Key.Substring("streetlight:".Length), out id))
                            ((IList)claimedStreetlights).Add(createStreetlight.Invoke(new object[] { id, state.Enabled }));
                    }
            }
            _mirror++;
            try
            {
                MethodInfo restore = Method(controller, "RestorePowerGrids", 2);
                if (restore == null) return DeferGraph("RestorePowerGrids missing");
                ClearNativeGrids(controller);
                restore.Invoke(controller, new[] { (object)serializedGrids, claimedStreetlights });
                ReconcileLinks(availableLinks, structures, streetlights);
                var subjects = new Subjects { Structures = structures, Lights = streetlights };
                foreach (State state in Last.Values) ApplyState(state, subjects);
                _graphFailure = MissingGraphKeys.Count > 0 ? "partial topology waiting for native structures" : null;
                return true;
            }
            finally { _mirror--; }
        }

        private static void ClearNativeGrids(object controller)
        {
            IEnumerable grids = GameBridge.Member(controller, "_powerGrids") as IEnumerable;
            MethodInfo unsubscribeProvider = Method(controller, "UnsubscribeProviderEvents", 1);
            if (grids != null && unsubscribeProvider != null)
                foreach (object grid in Enumerate(grids))
                    foreach (object provider in Enumerate(GameBridge.Member(grid, "Providers") as IEnumerable))
                        try { unsubscribeProvider.Invoke(controller, new[] { provider }); } catch (Exception) { }
            MethodInfo unsubscribePole = Method(controller, "UnsubscribeElectricPoleEvents", 1);
            IEnumerable poles = GameBridge.Member(controller, "_subscribedElectricPoles") as IEnumerable;
            if (poles != null && unsubscribePole != null)
                foreach (object pole in Enumerate(poles))
                    try { unsubscribePole.Invoke(controller, new[] { pole }); } catch (Exception) { }
            ClearCollection(grids);
            ClearCollection(GameBridge.Member(controller, "_consumerToGridMap"));
            // The native controller uses HashSet.Add to decide whether to rebind pole callbacks.
            ClearCollection(poles);
            ClearCollection(GameBridge.Member(controller, "_gridsWithUpdateRoutine"));
            foreach (object structure in PowerStructures())
                if (HasMethod(structure, "SetAssignedToPowerGrid", 1))
                    try { Invoke(structure, "SetAssignedToPowerGrid", false); } catch (Exception) { }
        }

        private static void ReconcileLinks(List<Link> desired, Dictionary<string, object> structures,
            Dictionary<string, object> streetlights)
        {
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            object electric = router == null ? null : GameBridge.Member(router, "ElectricController");
            IList connections = electric == null ? null : GameBridge.Member(electric, "Connections") as IList;
            if (connections == null) return;
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (Link link in desired)
                wanted.Add(link.PoleA + "|" + link.PoleB + "|" + link.Consumer);
            var remove = new List<object>();
            foreach (object connection in connections)
            {
                string value = (GraphKey(GameBridge.Member(connection, "PoleA")) ?? "") + "|"
                    + (GraphKey(GameBridge.Member(connection, "PoleB")) ?? "") + "|"
                    + (GraphKey(GameBridge.Member(connection, "Consumer")) ?? "");
                if (!wanted.Contains(value)) remove.Add(connection);
            }
            foreach (object connection in remove)
            {
                connections.Remove(connection);
                try
                {
                    InvokeOptional(connection, "OnDestroyExplicitly");
                    Destroy(connection);
                }
                catch (Exception) { }
            }
            var existing = new HashSet<string>(StringComparer.Ordinal);
            foreach (object connection in connections)
                existing.Add((GraphKey(GameBridge.Member(connection, "PoleA")) ?? "") + "|"
                    + (GraphKey(GameBridge.Member(connection, "PoleB")) ?? "") + "|"
                    + (GraphKey(GameBridge.Member(connection, "Consumer")) ?? ""));
            foreach (Link link in desired)
            {
                string signature = link.PoleA + "|" + link.PoleB + "|" + link.Consumer;
                if (existing.Contains(signature)) continue;
                object pole = structures[link.PoleA];
                if (!string.IsNullOrEmpty(link.PoleB))
                {
                    object other = structures[link.PoleB];
                    InvokeOptional(electric, "ConnectPolesAndUpdateCables", pole, other);
                }
                else if (!string.IsNullOrEmpty(link.Consumer))
                {
                    object consumer;
                    if (streetlights.TryGetValue(link.Consumer, out consumer))
                        consumer = GameBridge.Member(consumer, "StructureObject");
                    else structures.TryGetValue(link.Consumer, out consumer);
                    InvokeOptional(electric, "TryConnectConsumerAndUpdateCables", pole, consumer);
                }
            }
        }

        private static Dictionary<string, object> PowerStructureIndex(Graph graph)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (object structure in PowerStructures())
            {
                string key = Key(structure);
                if (!string.IsNullOrEmpty(key)) result[key] = structure;
            }
            IDictionary indexed = CityBuildings();
            if (indexed == null) return result;
            foreach (Grid grid in graph.Grids)
            {
                foreach (string key in grid.Providers) IncludeCityBuilding(key, indexed, result);
                foreach (string key in grid.Consumers) IncludeCityBuilding(key, indexed, result);
            }
            foreach (Link link in graph.Links) IncludeCityBuilding(link.Consumer, indexed, result);
            return result;
        }

        private static IDictionary CityBuildings()
        {
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            object city = GameBridge.Member(router, "BuildingsController") ?? GameBridge.Resolve("Controllers.BuildingsController");
            return GameBridge.Member(city, "BuildingsToId") as IDictionary;
        }

        private static object CityBuilding(IDictionary indexed, long id, string key)
        {
            object structure = indexed == null ? null : indexed[id];
            return GameBridge.Alive(structure) && Key(structure) == key ? structure : null;
        }

        private static void IncludeCityBuilding(string key, IDictionary indexed, Dictionary<string, object> result)
        {
            long id;
            if (string.IsNullOrEmpty(key) || result.ContainsKey(key) || !long.TryParse(key, out id)) return;
            object structure = CityBuilding(indexed, id, key);
            if (structure != null) result[key] = structure;
        }

        private static Dictionary<string, object> StreetlightIndex()
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (object streetlight in Streetlights())
            {
                string key = StreetlightKey(GameBridge.Member(streetlight, "StructureObject"));
                if (!string.IsNullOrEmpty(key)) result[key] = streetlight;
            }
            return result;
        }

        private static bool IsPole(object structure)
        {
            return structure != null && structure.GetType().Name == "ElectricPole";
        }

        private static bool DeferGraph(string reason)
        {
            _graphFailure = reason;
            return false;
        }

        private static List<object> PowerStructures()
        {
            return NetStructureOrders.PowerStructures();
        }

        private static object FindStructure(string key)
        {
            foreach (object structure in PowerStructures())
                if (Key(structure) == key) return structure;
            return null;
        }

        private static IEnumerable Streetlights()
        {
            object container = GameBridge.Resolve("Controllers.GatherableObjectContainer");
            IEnumerable values = GameBridge.Member(container, "Streetlights") as IEnumerable;
            return values ?? new object[0];
        }

        private static IList StreetlightList()
        {
            object container = GameBridge.Resolve("Controllers.GatherableObjectContainer");
            object values = GameBridge.Member(container, "Streetlights");
            IList list = values as IList;
            if (list != null) return list;
            IEnumerable enumerable = values as IEnumerable;
            if (enumerable == null) return new List<object>();
            var copied = new List<object>();
            foreach (object value in enumerable) copied.Add(value);
            return copied;
        }

        private static void ForgetPowerKey(string key)
        {
            if (string.IsNullOrEmpty(key) || !key.StartsWith("streetlight:", StringComparison.Ordinal)) return;
            State state;
            LinkedListNode<PendingState> node;
            if (!Last.TryGetValue(key, out state) && PendingStates.TryGetValue(key, out node)) state = node.Value.Sample;
            if (state != null && !string.IsNullOrEmpty(state.Owner))
                NetCoop.ForgetStructure(key, state.Owner);
        }

        private static object FindStreetlight(string key)
        {
            if (key == null) return null;
            foreach (object streetlight in Streetlights())
            {
                object structure = GameBridge.Member(streetlight, "StructureObject");
                if (StreetlightKey(structure) == key) return streetlight;
            }
            return null;
        }

        private static string StreetlightKey(object structure)
        {
            if (structure == null || structure.GetType().Name != "StreetlightStructure") return null;
            object streetlight = GameBridge.Member(structure, "_streetlight")
                ?? GameBridge.Member(structure, "streetlight");
            object id = streetlight == null ? null : GameBridge.Member(streetlight, "Id");
            return id == null ? null : "streetlight:" + id;
        }

        private static object EnergyWork(object structure)
        {
            object current = GameBridge.Member(structure, "CurrentWork");
            if (SelectedEnergyProperty(current) != null) return current;
            object production = GameBridge.Member(structure, "ProductionWork");
            if (SelectedEnergyProperty(production) != null) return production;
            return current ?? production;
        }

        private static PropertyInfo SelectedEnergyProperty(object work)
        {
            if (work == null) return null;
            PropertyInfo property = work.GetType().GetProperty("SelectedEnergyType", Instance);
            return property != null && property.PropertyType.IsEnum ? property : null;
        }

        private static bool HasMember(object target, string name)
        {
            return target != null && GameBridge.Member(target, name) != null;
        }

        private static bool HasMethod(object target, string name, int arity)
        {
            return Method(target, name, arity) != null;
        }

        private static void SetProperty(object target, string name, object value)
        {
            PropertyInfo property = target == null ? null : target.GetType().GetProperty(name, Instance);
            if (property == null || property.GetSetMethod(true) == null) throw new MissingMemberException(name);
            property.SetValue(target, value, null);
        }

        private static List<object> Enumerate(IEnumerable values)
        {
            var result = new List<object>();
            if (values != null) foreach (object value in values) result.Add(value);
            return result;
        }

        private static void ClearCollection(object value)
        {
            if (value != null) Invoke(value, "Clear");
        }

        private static void Destroy(object value)
        {
            Type unity = ReflectionUtil.FindType("UnityEngine.Object");
            MethodInfo destroy = unity == null ? null : unity.GetMethod("Destroy", BindingFlags.Public | BindingFlags.Static,
                null, new[] { unity }, null);
            if (destroy != null) destroy.Invoke(null, new[] { value });
        }

        private static MethodInfo Method(Type type, string name, int arity)
        {
            if (type == null) return null;
            foreach (MethodInfo method in type.GetMethods(Instance))
                if (method.Name == name && method.GetParameters().Length == arity) return method;
            return null;
        }

        private static MethodInfo Method(object target, string name, int arity)
        { return target == null ? null : Method(target.GetType(), name, arity); }

        private static object Invoke(object target, string name, params object[] args)
        {
            MethodInfo method = Method(target, name, args.Length);
            if (method == null) throw new MissingMethodException(name);
            return method.Invoke(target, args);
        }

        private static object InvokeOptional(object target, string name, params object[] args)
        {
            MethodInfo method = Method(target, name, args.Length);
            return method == null ? null : method.Invoke(target, args);
        }

        private static bool Finite(float value)
        { return !float.IsNaN(value) && !float.IsInfinity(value); }

        private static string Detail(Exception error)
        { return (error.InnerException ?? error).Message; }
    }
}
