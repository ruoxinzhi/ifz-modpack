using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>Native production and repair UI, executed only by the owning host seat.</summary>
    public static class NetStructureOrders
    {
        public const byte Production = 1, CancelProduction = 2, Repair = 3, CancelRepair = 4;
        public sealed class Intent
        {
            public byte Kind;
            public string Key = "", Recipe = "";
            public bool All;
        }
        private sealed class State
        {
            public string Key, Draft, Current, Next;
            public byte RepairState;
            public float Time, ProductionProgress, ProductionLimit, RepairProgress, Hp;
            public float SentAt;
            public bool CanCancel, HasProduction;
        }
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.structure-orders";
        private const int MaxStates = 16384, BatchSize = 32;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<string, State> Last = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Dictionary<string, State> Pending = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Queue<string> PendingKeys = new Queue<string>();
        private static readonly Dictionary<string, object> CandidateIndex = new Dictionary<string, object>(StringComparer.Ordinal);
        private static List<object> _candidates;
        private static float _refreshAt;
        private static readonly string[] Controllers = { "BuildingsController", "FarmlandsController",
            "TowersController", "WallsController", "GatesController", "MinefieldController",
            "FishermanStructureController", "ClayPitStructureController" };
        private static int _mirror, _cursor;
        private static float _clock, _fullClock;
        public static Func<bool> Active, GuestMode, CanSend;
        public static Func<string> MySeat;
        public static Func<string, bool> Unlocked;
        public static Func<List<object>> Snapshot;
        public static Action<Intent> Submit;
        public static Action<NetMessage> Broadcast;
        public static Action<string> Say;

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId);
            int count = 0;
            count += Hook("UI.InfoPanels.NestedUIElements.ProductionPanel", "OnProductionBarClicked", "ProductionPrefix");
            count += Hook("UI.InfoPanels.NewStructurePanelInfo", "OnRepairCallback", "RepairPrefix");
            count += Hook("UI.InfoPanels.NewStructurePanelInfo", "OnRepairAllCallback", "RepairAllPrefix");
            count += Hook("UI.InfoPanels.StructureInRepairPanelInfo", "OnCancelButtonClicked", "CancelRepairPrefix");
            count += Hook("Gameplay.Production.ProductionWork", "ChangeProduction", "MutationPrefix");
            count += Hook("Gameplay.Production.ProductionWork", "CancelNextProduction", "MutationPrefix");
            count += Hook("Gameplay.Rebuilding.Structure", "StartRepairing", "MutationPrefix");
            count += Hook("Gameplay.Production.ProductionWork", "Execute", "SimulationPrefix");
            count += Hook("Gameplay.Units.Workers.WorkSystem.Works.RepairStructureWork", "Execute", "SimulationPrefix");
            return count;
        }

        private static int Hook(string type, string method, string prefix)
        {
            Type t = ReflectionUtil.FindType(type);
            MethodInfo m = t == null ? null : t.GetMethod(method, Instance);
            if (m == null) return 0;
            Harmony.Patch(m, new HarmonyMethod(typeof(NetStructureOrders).GetMethod(prefix)), null);
            return 1;
        }

        public static void RemoveAll()
        {
            Harmony.UnpatchAll(HarmonyId); Reset();
            Active = GuestMode = CanSend = null; MySeat = null; Unlocked = null; Snapshot = null; Submit = null; Broadcast = null; Say = null;
        }
        public static void Reset()
        {
            Last.Clear(); Pending.Clear(); PendingKeys.Clear(); CandidateIndex.Clear(); _candidates = null; _refreshAt = 0f;
            _clock = _fullClock = 0f; _cursor = _mirror = 0;
        }
        private static bool IsActive() { return Active != null && Active(); }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }
        public static bool MutationPrefix() { return _mirror > 0 || !IsActive() || !IsGuest(); }
        public static bool SimulationPrefix() { return !IsActive() || !IsGuest(); }

        public static bool ProductionPrefix(object __instance, object __0, bool __1)
        {
            if (!IsActive() || _mirror > 0) return true;
            object work = GameBridge.Member(__instance, "_productionWork");
            object recipe = GameBridge.Member(__0, "ProductionData");
            // Locked bars only open native research information; they do not edit work.
            if (recipe != null && !ContentUnlocked(Id(recipe))) return true;
            object next = GameBridge.Member(work, "NextProductionData");
            bool result = Route(GameBridge.Member(work, "Structure"),
                next != null && Id(next) == Id(recipe) ? CancelProduction : Production, Id(recipe), __1);
            if (!IsGuest()) InvokeOptional(__instance, "RefreshWaitingState");
            return result;
        }
        public static bool RepairPrefix(object __instance) { return RepairFromPanel(__instance, false); }
        public static bool RepairAllPrefix(object __instance) { return RepairFromPanel(__instance, true); }
        private static bool RepairFromPanel(object panel, bool all)
        {
            if (!IsActive() || _mirror > 0) return true;
            return Route(GameBridge.Member(panel, "Structure") ?? GameBridge.Member(panel, "_displayedStructure"), Repair, "", all);
        }
        public static bool CancelRepairPrefix(object __instance)
        {
            if (!IsActive() || _mirror > 0) return true;
            object work = GameBridge.Member(__instance, "_displayedWork");
            return Route(GameBridge.Member(work, "Structure") ?? GameBridge.Member(__instance, "Structure"), CancelRepair, "", false);
        }
        private static bool Route(object structure, byte kind, string recipe, bool all)
        {
            string key = Key(structure);
            if (string.IsNullOrEmpty(key)) { Notify("建筑尚未同步，暂时不能操作"); return false; }
            if (MySeat == null || NetCoop.OwnerOfStructure(structure) != MySeat())
            { Notify("只能操作自己的建筑"); return false; }
            var intent = new Intent { Kind = kind, Key = key, Recipe = recipe ?? "", All = all };
            if (IsGuest())
            {
                if (CanSend != null && CanSend() && Submit != null) Submit(intent);
                else Notify("世界尚未同步，暂时不能操作");
            }
            else
            {
                string keep = NetCoop.CurrentOwner;
                NetCoop.Enter(MySeat());
                try { string refusal = Execute(intent); if (refusal != null) Notify(refusal); }
                finally { NetCoop.Enter(keep); }
            }
            return false;
        }
        private static void Notify(string text) { if (Say != null) Say(text); }

        public static string Execute(Intent intent)
        {
            if (IsGuest()) return "建筑操作只能由房主执行";
            if (intent == null || intent.Kind < Production || intent.Kind > CancelRepair
                || string.IsNullOrEmpty(intent.Key) || intent.Key.Length > 512 || intent.Recipe == null || intent.Recipe.Length > 256
                || intent.All && intent.Kind == CancelRepair) return "无效的建筑操作";
            string owner = NetCoop.CurrentOwner;
            if (string.IsNullOrEmpty(owner)) return "没有有效的玩家身份";
            List<object> structures = Structures();
            object source = Find(structures, intent.Key);
            if (source == null || NetCoop.OwnerOfStructure(source) != owner) return "建筑不存在或不属于你";
            string refusal = Validate(source, intent);
            if (refusal != null) return refusal;
            string draft = Id(GameBridge.Member(source, "Draft"));
            bool production = intent.Kind == Production || intent.Kind == CancelProduction;
            int family = ProductionFamily(source);
            int applied = 0;
            var changed = new List<State>();
            foreach (object structure in structures)
            {
                if (!ReferenceEquals(source, structure))
                {
                    if (!intent.All || NetCoop.OwnerOfStructure(structure) != owner) continue;
                    if (production ? family == 0 || ProductionFamily(structure) != family
                        : structure.GetType() != source.GetType() || Id(GameBridge.Member(structure, "Draft")) != draft) continue;
                }
                if (Validate(structure, intent) != null) continue;
                object work = GameBridge.Member(structure, "ProductionWork");
                if (intent.Kind == Production) Invoke(work, "ChangeProduction", RecipeFor(work, intent.Recipe));
                else if (intent.Kind == CancelProduction) Invoke(work, "CancelNextProduction");
                else if (intent.Kind == Repair) Invoke(structure, "StartRepairing");
                else Invoke(GameBridge.Member(structure, "RepairWork"), "DeleteWork");
                RefreshPanels(structure); applied++;
                State state = Describe(structure);
                State previous;
                if (state != null && (!Last.TryGetValue(state.Key, out previous) || Changed(state, previous)))
                { changed.Add(state); Remember(state); }
            }
            if (Broadcast != null) foreach (NetMessage packet in Pack(changed)) Broadcast(packet);
            return applied > 0 ? null : "建筑当前不能执行这个操作";
        }
        private static int ProductionFamily(object structure)
        {
            for (Type type = structure.GetType(); type != null; type = type.BaseType)
            {
                if (type.FullName == "Gameplay.Buildings.Building") return 1;
                if (type.FullName == "Gameplay.Rebuilding.Farmlands.Farmland") return 2;
            }
            return 0;
        }
        private static string Validate(object structure, Intent intent)
        {
            if (!GameBridge.Alive(structure) || Flag(structure, "IsNpcStructure") || !Flag(structure, "IsClaimedByPlayer")
                || Flag(structure, "IsDeconstructing") || Flag(structure, "IsDemolished")) return "建筑当前不可操作";
            if (intent.Kind == Production || intent.Kind == CancelProduction)
            {
                object work = GameBridge.Member(structure, "ProductionWork");
                if (!Flag(structure, "IsDone") || work == null || RecipeFor(work, intent.Recipe) == null
                    || !ContentUnlocked(intent.Recipe)) return "生产配方不可用或尚未解锁";
                if (intent.Kind == CancelProduction && Id(GameBridge.Member(work, "NextProductionData")) != intent.Recipe)
                    return "没有这个待切换配方";
            }
            else if (intent.Kind == Repair)
            {
                object machine = GameBridge.Member(structure, "StateMachine");
                object health = GameBridge.Member(structure, "Health");
                if (!Flag(structure, "IsRepairable") || Flag(structure, "IsRepairing") || health == null || Flag(health, "IsMax")
                    || !(Flag(machine, "IsCompleted") || Flag(machine, "IsRuined"))) return "建筑当前不能维修";
            }
            else if (!Flag(structure, "IsRepairing") || !Flag(GameBridge.Member(structure, "RepairWork"), "CanCancel"))
                return "这项维修不能取消";
            return null;
        }
        private static bool ContentUnlocked(string id)
        {
            if (Unlocked != null) return Unlocked(id);
            Type save = ReflectionUtil.FindType("SaveHandler") ?? ReflectionUtil.FindType("Ifz.SaveHandler");
            PropertyInfo property = save == null ? null : save.GetProperty("SaveData", BindingFlags.Static | BindingFlags.Public);
            object data = property == null ? null : property.GetValue(null, null);
            return Equals(InvokeOptional(GameBridge.Member(data, "ContentStateController"), "IsContentUnlocked", id), true);
        }

        public static List<NetMessage> Baseline()
        {
            var states = new List<State>();
            foreach (object structure in Structures())
            { State state = Describe(structure); if (state != null) states.Add(state); }
            return Pack(states);
        }
        public static void Tick(float dt, Action<NetMessage> broadcast)
        {
            if (!IsActive() || IsGuest() || broadcast == null) return;
            _clock += Math.Max(0f, dt); _fullClock += Math.Max(0f, dt);
            if (_clock < 0.25f) return;
            _clock = 0f;
            RefreshCandidates();
            List<object> structures = _candidates;
            var changed = new List<State>();
            int count = Math.Min(256, structures.Count);
            for (int n = 0; n < count; n++)
            {
                if (_cursor >= structures.Count) _cursor = 0;
                State state = Describe(structures[_cursor++]);
                if (state == null) continue;
                State previous;
                if (!Last.TryGetValue(state.Key, out previous) || Changed(state, previous) || _fullClock - previous.SentAt >= 5f)
                { changed.Add(state); Remember(state); }
            }
            foreach (NetMessage message in Pack(changed)) broadcast(message);
        }
        private static void Remember(State state) { state.SentAt = _fullClock; Last[state.Key] = state; }
        private static bool Changed(State a, State b)
        {
            return a.Draft != b.Draft || a.Current != b.Current || a.Next != b.Next || a.HasProduction != b.HasProduction
                || a.RepairState != b.RepairState || a.CanCancel != b.CanCancel || Math.Abs(a.Hp - b.Hp) >= 0.05f
                || Math.Abs(a.Time - b.Time) >= 0.05f || Math.Abs(a.ProductionProgress - b.ProductionProgress) >= 0.002f
                || Math.Abs(a.ProductionLimit - b.ProductionLimit) >= 0.002f
                || Math.Abs(a.RepairProgress - b.RepairProgress) >= 0.002f;
        }
        private static State Describe(object structure)
        {
            if (!GameBridge.Alive(structure)) return null;
            string key = Key(structure);
            if (string.IsNullOrEmpty(key) || NetCoop.OwnerOfStructure(structure) == null) return null;
            object work = GameBridge.Member(structure, "ProductionWork"), repair = GameBridge.Member(structure, "RepairWork");
            object machine = GameBridge.Member(structure, "StateMachine");
            return new State { Key = key, Draft = Id(GameBridge.Member(structure, "Draft")),
                Current = Id(GameBridge.Member(work, "ProductionData")), Next = Id(GameBridge.Member(work, "NextProductionData")),
                Time = Number(work, "CurrentProductionTime"), ProductionProgress = Number(work, "Progress"),
                ProductionLimit = Number(work, "ProductionLimit"),
                HasProduction = work != null, RepairState = (byte)(Flag(machine, "IsRepairing") ? 2
                    : Flag(machine, "IsRuined") ? 3 : Flag(machine, "IsCompleted") ? 1 : 0),
                RepairProgress = Number(repair, "Progress"), CanCancel = Flag(repair, "CanCancel"),
                Hp = Number(GameBridge.Member(structure, "Health"), "Hp") };
        }
        private static List<NetMessage> Pack(List<State> states)
        {
            var packets = new List<NetMessage>();
            for (int start = 0; start < states.Count; start += BatchSize)
            {
                int count = Math.Min(BatchSize, states.Count - start); var writer = new NetWriter().U16((ushort)count);
                for (int i = start; i < start + count; i++)
                {
                    State s = states[i]; writer.Text(s.Key).Text(s.Draft).Bool(s.HasProduction).Text(s.Current).Text(s.Next)
                        .F32(s.Time).F32(s.ProductionProgress).F32(s.ProductionLimit)
                        .U8(s.RepairState).F32(s.RepairProgress).Bool(s.CanCancel).F32(s.Hp);
                }
                packets.Add(new NetMessage(NetMsg.StructureState, writer.Build()));
            }
            return packets;
        }
        public static void Receive(NetMessage message)
        {
            if (!IsActive() || !IsGuest() || message == null || message.Type != NetMsg.StructureState) return;
            var reader = new NetReader(message.Payload); int count = reader.U16();
            if (count > BatchSize) throw new InvalidOperationException("invalid structure state batch");
            var decoded = new List<State>();
            for (int i = 0; i < count; i++)
            {
                var s = new State { Key = reader.Text(), Draft = reader.Text(), HasProduction = reader.Bool(),
                    Current = reader.Text(), Next = reader.Text(), Time = reader.F32(), ProductionProgress = reader.F32(),
                    ProductionLimit = reader.F32(),
                    RepairState = reader.U8(), RepairProgress = reader.F32(), CanCancel = reader.Bool(), Hp = reader.F32() };
                if (string.IsNullOrEmpty(s.Key) || s.Key.Length > 512 || string.IsNullOrEmpty(s.Draft) || s.Draft.Length > 256 || s.Current.Length > 256 || s.Next.Length > 256
                    || s.RepairState > 3 || !Finite(s.Time) || s.Time < 0f || !Finite(s.ProductionProgress) || s.ProductionProgress < 0f
                    || !Finite(s.ProductionLimit) || s.ProductionLimit < -1f
                    || !Finite(s.RepairProgress) || s.RepairProgress < 0f || s.RepairProgress > 1f || !Finite(s.Hp) || s.Hp < 0f)
                    throw new InvalidOperationException("invalid structure state");
                decoded.Add(s);
            }
            if (reader.HasMore()) throw new InvalidOperationException("unexpected structure state tail");
            foreach (State s in decoded)
            {
                if (!Pending.ContainsKey(s.Key))
                { if (Pending.Count >= MaxStates) throw new InvalidOperationException("too many pending structures"); PendingKeys.Enqueue(s.Key); }
                Pending[s.Key] = s;
            }
        }
        public static void ApplyPending()
        {
            if (!IsActive() || !IsGuest() || Pending.Count == 0) return;
            RefreshCandidates();
            int count = Math.Min(BatchSize * 2, PendingKeys.Count);
            for (int i = 0; i < count; i++)
            {
                string key = PendingKeys.Dequeue(); State state; object structure;
                if (!Pending.TryGetValue(key, out state)) continue;
                if (!CandidateIndex.TryGetValue(key, out structure) || !GameBridge.Alive(structure) || !Apply(structure, state)) PendingKeys.Enqueue(key);
                else Pending.Remove(key);
            }
        }
        private static void RefreshCandidates()
        {
            float now = UnityEngine.Time.unscaledTime;
            if (_candidates != null && now < _refreshAt) return;
            _refreshAt = now + 0.75f;
            var candidates = new List<object>(); CandidateIndex.Clear();
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (object structure in Structures())
            {
                string key = Key(structure);
                if (string.IsNullOrEmpty(key) || NetCoop.OwnerOfStructure(structure) == null || ambiguous.Contains(key)) continue;
                if (CandidateIndex.ContainsKey(key)) { CandidateIndex.Remove(key); ambiguous.Add(key); continue; }
                CandidateIndex[key] = structure;
            }
            candidates.AddRange(CandidateIndex.Values);
            _candidates = candidates;
            var retired = new List<string>();
            foreach (string key in Last.Keys) if (!CandidateIndex.ContainsKey(key)) retired.Add(key);
            foreach (string key in retired) Last.Remove(key);
        }
        private static bool Apply(object structure, State state)
        {
            if (Id(GameBridge.Member(structure, "Draft")) != state.Draft) return false;
            _mirror++;
            try
            {
                object originalWork = GameBridge.Member(structure, "ProductionWork");
                bool refreshProduction = false;
                object health = GameBridge.Member(structure, "Health");
                float max = Number(health, "MaxHp");
                if (health != null) Invoke(health, "SetHp", max > 0f ? Math.Min(max, state.Hp) : state.Hp);
                object machine = GameBridge.Member(structure, "StateMachine");
                string desired = state.RepairState == 2 ? "Repairing" : state.RepairState == 3 ? "Ruined" : "Completed";
                bool needsProduction = state.HasProduction && state.RepairState != 0
                    && GameBridge.Member(structure, "ProductionWork") == null;
                if (state.RepairState != 0 && (state.RepairState != 2 || needsProduction) && Flag(machine, "IsRepairing"))
                {
                    // Native repair deletion owns its transition and event unsubscription.
                    // The guest never consumes these resources, and must not refund a prior local copy.
                    object previous = GameBridge.Member(structure, "RepairWork");
                    IDictionary used = GameBridge.Member(previous, "UsedResources") as IDictionary;
                    if (used != null) used.Clear();
                    Invoke(previous, "DeleteWork");
                }
                // A repairing placeable is created as unfinished by the building baseline.
                // Native Completed owns production creation, including its presentation bindings.
                if (needsProduction && GameBridge.Member(structure, "ProductionWork") == null)
                    ChangeState(machine, "Completed");
                if (state.RepairState != 0 && !Flag(machine, "Is" + desired)) ChangeState(machine, desired);
                object repair = GameBridge.Member(structure, "RepairWork");
                if (state.RepairState == 2)
                {
                    if (repair == null) return false;
                    Invoke(repair, "SetProgress", state.RepairProgress, true);
                    InvokeOptional(repair, "SetCancelStatus", state.CanCancel);
                    // Native progress callbacks consume resources and change HP. Only update panel presentation below.
                }
                object work = GameBridge.Member(structure, "ProductionWork");
                if (state.HasProduction)
                {
                    if (work == null) return false;
                    object current = RecipeFor(work, state.Current), next = RecipeFor(work, state.Next);
                    if (state.Current.Length > 0 && current == null || state.Next.Length > 0 && next == null) return false;
                    bool currentChanged = !Equals(GameBridge.Member(work, "ProductionData"), current);
                    bool nextChanged = !Equals(GameBridge.Member(work, "NextProductionData"), next);
                    refreshProduction = !ReferenceEquals(originalWork, work)
                        || (Number(work, "ProductionLimit") == 0f) != (state.ProductionLimit == 0f);
                    Invoke(work, "SetProductionLimit", state.ProductionLimit);
                    Write(work, "_productionData", current); Write(work, "_nextProductionData", next);
                    Write(work, "CurrentProductionTime", state.Time);
                    if (currentChanged) Raise(work, "OnProductionDataChange", current);
                    if (nextChanged) Raise(work, "OnNextProductionDataChange", next);
                    InvokeOptional(work, "SetProgress", state.ProductionProgress, true);
                    Raise(work, "OnProgressUpdated", state.ProductionProgress);
                }
                if (health != null) Invoke(health, "SetHp", max > 0f ? Math.Min(max, state.Hp) : state.Hp);
                RefreshPanels(structure, refreshProduction);
                return true;
            }
            catch (Exception e) { ModPackLog.Warn("structure mirror: " + e.Message); return false; }
            finally { _mirror--; }
        }
        private static void RefreshPanels(object structure, bool productionChanged = false)
        {
            object controller = GameBridge.Member(structure, "InfoPanelController");
            if (controller == null) return;
            RefreshPanel(GameBridge.Member(controller, "CurrentDisplayedPanel"), structure, productionChanged);
            RefreshPanel(GameBridge.Member(controller, "CurrentSecondDisplayedPanel"), structure, productionChanged);
        }
        private static void RefreshPanel(object panel, object structure, bool productionChanged)
        {
            if (panel == null || !ReferenceEquals(GameBridge.Member(panel, "Structure"), structure)) return;
            object production = GameBridge.Member(panel, "productionPanel");
            if (productionChanged)
            {
                InvokeOptional(production, "ShowModuleWithStructure", structure);
                object draft = GameBridge.Member(structure, "Draft");
                if (Flag(draft, "HasProductionModule") && Flag(GameBridge.Member(draft, "ProductionsData"), "isProductionLimited"))
                {
                    bool available = Number(GameBridge.Member(structure, "ProductionWork"), "ProductionLimit") > 0f;
                    RefreshModule(GameBridge.Member(panel, "storagePanel"), structure,
                        available && Flag(draft, "HasStorageModule") && !Flag(draft, "IsPrivateStockroom"));
                    RefreshModule(GameBridge.Member(panel, "workersPanel"), structure, available && Flag(draft, "HasWorkersModule"));
                }
            }
            InvokeOptional(production, "RefreshWaitingState");
            object repair = GameBridge.Member(structure, "RepairWork");
            if (repair != null && ReferenceEquals(GameBridge.Member(panel, "_displayedWork"), repair))
            {
                InvokeOptional(panel, "UpdateProgressPercent", Number(repair, "Progress"));
                object button = GameBridge.Member(panel, "cancelButton");
                InvokeOptional(GameBridge.Member(button, "gameObject"), "SetActive", Flag(repair, "CanCancel"));
            }
        }
        private static void RefreshModule(object module, object structure, bool enabled)
        {
            InvokeOptional(module, "Disable");
            if (enabled) InvokeOptional(module, "Enable", structure, true);
        }
        private static void ChangeState(object machine, string name)
        {
            MethodInfo method = Method(machine, "ChangeTo", 2) ?? Method(machine, "ChangeTo", 1);
            if (method == null) throw new MissingMethodException("ChangeTo");
            object state = Enum.Parse(method.GetParameters()[0].ParameterType, name);
            method.Invoke(machine, method.GetParameters().Length == 2 ? new[] { state, (object)false } : new[] { state });
        }
        private static List<object> Structures()
        {
            var result = new List<object>(); var seen = new HashSet<object>();
            if (Snapshot != null) { CollectOwned(Snapshot(), result, seen); return result; }
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            foreach (string field in Controllers)
            {
                object controller = GameBridge.Member(router, field);
                if (controller == null && field == "BuildingsController") controller = GameBridge.Resolve("Controllers.BuildingsController");
                IEnumerable items = (GameBridge.Member(controller, "Objects") ?? GameBridge.Member(controller, "Buildings")
                    ?? GameBridge.Member(controller, "Gates")) as IEnumerable;
                CollectOwned(items, result, seen);
            }
            return result;
        }
        private static void CollectOwned(IEnumerable items, List<object> result, HashSet<object> seen)
        {
            if (items == null) return;
            foreach (object item in items)
            {
                if (result.Count >= MaxStates) break;
                if (GameBridge.Alive(item) && NetCoop.OwnerOfStructure(item) != null && seen.Add(item)) result.Add(item);
            }
        }
        private static object Find(List<object> structures, string key)
        { object found = null; foreach (object s in structures) if (Key(s) == key) { if (found != null) return null; found = s; } return found; }
        private static string Key(object s) { return s == null ? null : InvokeOptional(s, "GetId") as string; }
        private static string Id(object s) { return GameBridge.Member(s, "Id") as string ?? ""; }
        private static bool Flag(object s, string name) { return Equals(GameBridge.Member(s, name), true); }
        private static float Number(object s, string name) { object value = GameBridge.Member(s, name); return value == null ? 0f : Convert.ToSingle(value); }
        private static bool Finite(float n) { return !float.IsNaN(n) && !float.IsInfinity(n); }
        private static object RecipeFor(object work, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            return InvokeOptional(GameBridge.Member(work, "Data"), "GetProductionData", id);
        }
        private static MethodInfo Method(object target, string name, int count)
        {
            if (target != null) foreach (MethodInfo method in target.GetType().GetMethods(Instance))
                if (method.Name == name && method.GetParameters().Length == count) return method;
            return null;
        }
        private static object Invoke(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); if (method == null) throw new MissingMethodException(name); return method.Invoke(target, args); }
        private static object InvokeOptional(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); return method == null ? null : method.Invoke(target, args); }
        private static FieldInfo Field(object target, string name)
        {
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            { FieldInfo field = type.GetField(name, Instance | BindingFlags.DeclaredOnly); if (field != null) return field; }
            return null;
        }
        private static void Write(object target, string name, object value)
        {
            FieldInfo field = Field(target, name) ?? Field(target, "<" + name + ">k__BackingField");
            if (field == null) throw new MissingFieldException(name); field.SetValue(target, value);
        }
        private static void Raise(object target, string name, object value)
        { FieldInfo field = Field(target, name); Delegate action = field == null ? null : field.GetValue(target) as Delegate; if (action != null) action.DynamicInvoke(value); }
    }
}
