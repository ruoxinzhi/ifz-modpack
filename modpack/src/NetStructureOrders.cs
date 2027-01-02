using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>Native production and repair UI, executed only by the owning host seat.</summary>
    public static class NetStructureOrders
    {
        public const byte Production = 1, CancelProduction = 2, Repair = 3, CancelRepair = 4,
            Claim = 5;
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
            public List<NetWorkOrders.WorkState> Workforce;
            public readonly Dictionary<string, float> RepairCosts = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> RepairRemaining = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> RepairTotal = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> RepairUsed = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> RepairCrates = new Dictionary<string, int>(StringComparer.Ordinal);
        }
        private sealed class RepairPresentation
        {
            public object Structure, Work;
            public State State;
        }
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.structure-orders";
        private const int MaxStates = 16384, BatchSize = 32, MaxRepairResources = 256;
        private const int PreferredPacketBytes = 256 * 1024;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<string, State> Last = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Dictionary<string, State> Pending = new Dictionary<string, State>(StringComparer.Ordinal);
        private static readonly Queue<string> PendingKeys = new Queue<string>();
        private static readonly Dictionary<string, long> Removed = new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly Queue<KeyValuePair<string, long>> RemovalOrder = new Queue<KeyValuePair<string, long>>();
        private static long _removalGeneration;
        private static readonly Dictionary<string, object> CandidateIndex = new Dictionary<string, object>(StringComparer.Ordinal);
        private static readonly Dictionary<string, RepairPresentation> RepairDisplays = new Dictionary<string, RepairPresentation>(StringComparer.Ordinal);
        private static List<object> _candidates;
        private static float _refreshAt;
        private static readonly string[] Controllers = { "BuildingsController", "FarmlandsController",
            "TowersController", "WallsController", "GatesController", "MinefieldController",
            "FishermanStructureController", "ClayPitStructureController", "SolarFarmsController",
            "WindTurbinesController", "ElectricController" };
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
            count += Hook("UI.InfoPanels.NewStructurePanelInfo", "OnClaimCallback", "ClaimPrefix");
            count += Hook("UI.InfoPanels.NewStructurePanelInfo", "OnCustomizeCallback", nameof(HostOnlyActionPrefix));
            count += Hook("UI.InfoPanels.RuinedStructurePanelInfo", "OnClaimClicked", "ClaimPrefix");
            count += Hook("UI.InfoPanels.RuinedStructurePanelInfo", "OnRepairButtonClicked", "RepairPrefix");
            count += Hook("UI.InfoPanels.RuinedStructurePanelInfo", "OnRepairAllButtonClicked", "RepairAllPrefix");
            count += Hook("UI.InfoPanels.CustomizationProcessPanel", "OnCancelButtonClicked", nameof(HostOnlyActionPrefix));
            count += Hook("Controllers.CustomizeBuildingController", "OnConstructionConfirmed", nameof(HostOnlyActionPrefix));
            count += Hook("Gameplay.Units.Workers.WorkSystem.Works.CustomizationWork", "DeleteWork", nameof(HostOnlyActionPrefix));
            // Buttons and hotkeys meet here. No command routes these jobs to the host;
            // keep the work methods themselves available to the native loader and replicas.
            foreach (string action in new[] { "OnDeconstructCallback", "OnDeadaptCallback", "OnPlantExplosivesCallback", "OnDetonateCallback" })
                count += Hook("UI.InfoPanels.NewStructurePanelInfo", action, nameof(HostOnlyActionPrefix));
            foreach (string panel in new[] { "UI.InfoPanels.WorksPanels.DemolishWorkPanel", "UI.InfoPanels.WorksPanels.DeadaptWorkPanel" })
            {
                count += Hook(panel, "OnDeleted", nameof(HostOnlyActionPrefix));
                count += Hook(panel, "OnResumed", nameof(HostOnlyActionPrefix));
            }
            count += Hook("UI.InfoPanels.StructurePlantingExplosivesPanelInfo", "OnCancelButtonClicked", nameof(HostOnlyActionPrefix));
            count += Hook("UI.InfoPanels.StructureInRepairPanelInfo", "OnCancelButtonClicked", "CancelRepairPrefix");
            count += Hook("UI.InfoPanels.StructureInRepairPanelInfo", "UpdateCostProgress", "RepairCostProgressPrefix");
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
            NetWorkOrders.Reset();
            Last.Clear(); Pending.Clear(); PendingKeys.Clear(); CandidateIndex.Clear(); _candidates = null; _refreshAt = 0f;
            Removed.Clear(); RemovalOrder.Clear(); _removalGeneration = 0;
            RepairDisplays.Clear();
            _clock = _fullClock = 0f; _cursor = _mirror = 0;
        }
        private static bool IsActive() { return Active != null && Active(); }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }
        internal static void StructureCreated(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            Removed.Remove(key); _candidates = null; _refreshAt = 0f;
        }
        internal static void HideForVision(string key)
        {
            if (!IsGuest() || string.IsNullOrEmpty(key)) return;
            // A construction withdrawal also retires older workforce updates
            // already queued by this channel, while allowing an unchanged reveal.
            Pending.Remove(key); RepairDisplays.Remove(key);
            NetWorkOrders.ForgetStructure(key);
        }
        internal static void StructureRemoved(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            Pending.Remove(key); Last.Remove(key); CandidateIndex.Remove(key); RepairDisplays.Remove(key);
            NetWorkOrders.ForgetStructure(key);
            long generation = ++_removalGeneration; Removed[key] = generation;
            RemovalOrder.Enqueue(new KeyValuePair<string, long>(key, generation));
            // Cover a full supported world of recent removals without retaining
            // every historical native id for the lifetime of a long-running room.
            while (RemovalOrder.Count > MaxStates)
            {
                KeyValuePair<string, long> old = RemovalOrder.Dequeue(); long current;
                if (Removed.TryGetValue(old.Key, out current) && current == old.Value) Removed.Remove(old.Key);
            }
            if (PendingKeys.Count > MaxStates)
            {
                var live = new Queue<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
                while (PendingKeys.Count > 0)
                { string pending = PendingKeys.Dequeue(); if (Pending.ContainsKey(pending) && seen.Add(pending)) live.Enqueue(pending); }
                while (live.Count > 0) PendingKeys.Enqueue(live.Dequeue());
            }
            _candidates = null; _refreshAt = 0f;
        }
        public static bool MutationPrefix() { return _mirror > 0 || !IsGuest(); }
        public static bool SimulationPrefix() { return !IsGuest(); }
        public static bool HostOnlyActionPrefix()
        {
            if (MutationPrefix()) return true;
            Notify("请让房主在建筑面板执行此操作。");
            return false;
        }

        public static void RepairCostProgressPrefix(object __0, object __1, ref float __2, ref float __3)
        {
            if (!IsGuest() || __0 == null || __1 == null) return;
            string key = Key(__0); RepairPresentation display;
            if (key == null || !RepairDisplays.TryGetValue(key, out display)
                || !ReferenceEquals(display.Structure, __0)
                || !ReferenceEquals(display.Work, GameBridge.Member(__0, "RepairWork"))) return;
            string resource = __1.ToString(); int total, used, crates;
            if (!display.State.RepairTotal.TryGetValue(resource, out total)) return;
            display.State.RepairUsed.TryGetValue(resource, out used);
            display.State.RepairCrates.TryGetValue(resource, out crates);
            // ResourceUsed also counts delivered crates. Override only the native UI's
            // arguments; guest containers remain untouched for transport and refunds.
            __2 = (long)used + crates; __3 = total;
        }

        public static bool ProductionPrefix(object __instance, object __0, bool __1)
        {
            if (_mirror > 0 || !IsActive() && !IsGuest()) return true;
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
        public static bool ClaimPrefix(object __instance)
        {
            if (_mirror > 0 || !IsActive() && !IsGuest()) return true;
            object structure = GameBridge.Member(__instance, "_displayedStructure")
                ?? GameBridge.Member(__instance, "Structure");
            string key = Key(structure);
            if (string.IsNullOrEmpty(key)) { Notify("建筑尚未同步，暂时不能认领"); return false; }
            if (Equals(GameBridge.Member(structure, "IsClaimedByPlayer"), true))
            { Notify("这栋建筑已经被认领"); return false; }
            if (MySeat == null) { Notify("玩家身份尚未就绪"); return false; }
            string owner = NetCoop.OwnerOfStructure(structure);
            if (!string.IsNullOrEmpty(owner) && owner != MySeat())
            { Notify("这栋建筑属于其他玩家"); return false; }
            if (IsGuest())
            {
                if (CanSend == null || !CanSend() || Submit == null)
                { Notify("世界尚未同步，暂时不能认领"); return false; }
                Submit(new Intent { Kind = Claim, Key = key });
                HideClaimButton(__instance);
                return false;
            }
            string keep = NetCoop.CurrentOwner;
            try
            {
                NetCoop.Enter(MySeat());
                string refusal = ExecuteClaim(structure, MySeat());
                if (refusal != null) { Notify(refusal); return false; }
                HideClaimButton(__instance);
                return false;
            }
            finally { NetCoop.Enter(keep); }
        }
        private static void HideClaimButton(object panel)
        {
            object button = GameBridge.Member(panel, "claimButton");
            object go = GameBridge.Member(button, "gameObject");
            PromiseSetActive(go, false);
        }
        private static void PromiseSetActive(object go, bool active)
        {
            try { GameBridge.Method(go == null ? null : go.GetType(), "SetActive", 1)?.Invoke(go, new object[] { active }); }
            catch (Exception) { }
        }
        private static bool RepairFromPanel(object panel, bool all)
        {
            if (_mirror > 0 || !IsActive() && !IsGuest()) return true;
            return Route(GameBridge.Member(panel, "Structure") ?? GameBridge.Member(panel, "_displayedStructure"), Repair, "", all);
        }
        public static bool CancelRepairPrefix(object __instance)
        {
            if (_mirror > 0 || !IsActive() && !IsGuest()) return true;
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
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能改变世界状态";
            if (IsGuest()) return "建筑操作只能由房主执行";
            if (intent == null || intent.Kind < Production || intent.Kind > Claim
                || string.IsNullOrEmpty(intent.Key) || intent.Key.Length > 512 || intent.Recipe == null || intent.Recipe.Length > 256
                || intent.All && intent.Kind == CancelRepair) return "无效的建筑操作";
            string owner = NetCoop.CurrentOwner;
            if (string.IsNullOrEmpty(owner)) return "没有有效的玩家身份";
            List<object> structures = Structures(intent.Kind != Claim);
            object source = Find(structures, intent.Key);
            if (source == null) return "建筑不存在或不属于你";
            if (intent.Kind == Claim) return ExecuteClaim(source, owner);
            if (NetCoop.OwnerOfStructure(source) != owner) return "建筑不存在或不属于你";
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
        private static string ExecuteClaim(object structure, string owner)
        {
            if (!GameBridge.Alive(structure) || Flag(structure, "IsNpcStructure")
                || Flag(structure, "IsDeconstructing") || GameBridge.IsDemolishedOrRubble(structure))
                return "建筑当前不可认领";
            string existing = NetCoop.OwnerOfStructure(structure);
            if (!string.IsNullOrEmpty(existing) && existing != owner)
                return "这栋建筑属于其他玩家";
            if (Flag(structure, "IsClaimedByPlayer"))
                return existing == owner ? null : "这栋建筑已经被认领";
            string key = Key(structure);
            InvokeOptional(structure, "MakePartOfZone");
            if (!Flag(structure, "IsClaimedByPlayer")) return "认领未生效";
            if (!NetCoop.BindStructure(structure, owner))
            {
                InvokeOptional(structure, "MarkAsUnclaimedByPlayer");
                return "建筑归属无法登记";
            }
            object purse = NetEconomy.PurseFor(owner);
            if (purse != null) NetEconomy.BindStructure(structure, purse);
            object draft = GameBridge.Member(structure, "Draft");
            bool stockroom = Equals(GameBridge.Member(draft, "HasStorageModule"), true)
                && Equals(GameBridge.Member(draft, "IsStockroom"), true)
                && !Equals(GameBridge.Member(draft, "IsPrivateStockroom"), true);
            if (stockroom && NetTreasury.Native
                && !NetTreasury.AdoptStockroom(structure))
            {
                InvokeOptional(structure, "MarkAsUnclaimedByPlayer");
                NetCoop.ForgetStructure(key, owner);
                return "仓库登记失败";
            }
            NetCoop.MarkDirty();
            return null;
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
                || Flag(structure, "IsDeconstructing") || GameBridge.IsDemolishedOrRubble(structure)) return "建筑当前不可操作";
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
        { return Baseline(null); }

        public static List<NetMessage> Baseline(Func<string, bool> include, Action<string> included = null)
        {
            var states = new List<State>();
            foreach (object structure in Structures())
            {
                if (include != null && !include(Key(structure))) continue;
                State state = Describe(structure);
                if (state != null)
                { states.Add(state); if (included != null) included(state.Key); }
            }
            return Pack(states);
        }
        public static IEnumerable<NetMessage> BaselineStream()
        {
            var bodies = new List<byte[]>(); var workforces = new List<byte[]>(); int bytes = 4, visited = 0, scanned = 0, owned = 0;
            foreach (object structure in Structures(false))
            {
                if (++scanned == 128) { scanned = 0; yield return null; }
                if (!GameBridge.Alive(structure) || NetCoop.OwnerOfStructure(structure) == null) continue;
                if (owned++ == MaxStates) break;
                List<NetWorkOrders.WorkState> workforce = null;
                foreach (bool step in NetWorkOrders.DescribeSteps(structure, value => workforce = value)) yield return null;
                State state = DescribeCaptured(structure, workforce, true); if (state == null) continue;
                byte[] body = EncodeBody(state); var workers = new NetWriter().Text(state.Key);
                foreach (bool step in NetWorkOrders.WriteStatesSteps(workers, workforce)) yield return null;
                byte[] roster = workers.Build(); int entryBytes = checked(body.Length + roster.Length);
                if ((long)entryBytes + 4 >= NetLink.MaxFrameBytes)
                    throw new InvalidOperationException("Native structure workforce exceeds the transport frame limit");
                if (bodies.Count > 0 && (bodies.Count >= BatchSize || (long)bytes + entryBytes > PreferredPacketBytes))
                { yield return PackBatch(bodies, workforces, bytes); bodies.Clear(); workforces.Clear(); bytes = 4; }
                bodies.Add(body); workforces.Add(roster); bytes += entryBytes;
                if (++visited == BatchSize) { visited = 0; yield return null; }
            }
            if (bodies.Count > 0) yield return PackBatch(bodies, workforces, bytes);
        }
        public static void Tick(float dt, Action<NetMessage> broadcast)
        {
            if (!IsActive() || IsGuest() || broadcast == null) return;
            _fullClock += Math.Max(0f, dt);
            if (!NetCadence.Due(ref _clock, dt, .25f)) return;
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
                || Math.Abs(a.RepairProgress - b.RepairProgress) >= 0.002f || RepairCostsChanged(a, b)
                || WorkLedgerChanged(a.RepairRemaining, b.RepairRemaining) || WorkLedgerChanged(a.RepairTotal, b.RepairTotal)
                || WorkLedgerChanged(a.RepairUsed, b.RepairUsed) || WorkLedgerChanged(a.RepairCrates, b.RepairCrates)
                || NetWorkOrders.Changed(a.Workforce, b.Workforce);
        }
        private static bool RepairCostsChanged(State a, State b)
        {
            if (a.RepairCosts.Count != b.RepairCosts.Count) return true;
            foreach (var cost in a.RepairCosts)
            { float previous; if (!b.RepairCosts.TryGetValue(cost.Key, out previous) || cost.Value != previous) return true; }
            return false;
        }
        private static bool WorkLedgerChanged(Dictionary<string, int> a, Dictionary<string, int> b)
        {
            if (a.Count != b.Count) return true;
            foreach (var cost in a) { int previous; if (!b.TryGetValue(cost.Key, out previous) || cost.Value != previous) return true; }
            return false;
        }
        private static State Describe(object structure) { return DescribeCaptured(structure, null, false); }
        private static State DescribeCaptured(object structure, List<NetWorkOrders.WorkState> workforce, bool captured)
        {
            if (!GameBridge.Alive(structure)) return null;
            string key = Key(structure);
            if (string.IsNullOrEmpty(key) || NetCoop.OwnerOfStructure(structure) == null) return null;
            object work = GameBridge.Member(structure, "ProductionWork"), repair = GameBridge.Member(structure, "RepairWork");
            object machine = GameBridge.Member(structure, "StateMachine");
            var state = new State { Key = key, Draft = Id(GameBridge.Member(structure, "Draft")),
                Workforce = captured ? workforce : NetWorkOrders.Describe(structure),
                Current = Id(GameBridge.Member(work, "ProductionData")), Next = Id(GameBridge.Member(work, "NextProductionData")),
                Time = Number(work, "CurrentProductionTime"), ProductionProgress = Number(work, "Progress"),
                ProductionLimit = Number(work, "ProductionLimit"),
                HasProduction = work != null, RepairState = (byte)(Flag(machine, "IsRepairing") ? 2
                    : Flag(machine, "IsRuined") ? 3 : Flag(machine, "IsCompleted") ? 1 : IsState(machine, "Depleted") ? 4 : 0),
                RepairProgress = Number(repair, "Progress"), CanCancel = Flag(repair, "CanCancel"),
                Hp = Number(GameBridge.Member(structure, "Health"), "Hp") };
            IDictionary costs = InvokeOptional(structure, "GetRepairCost") as IDictionary;
            if (costs != null) foreach (DictionaryEntry cost in costs)
                state.RepairCosts.Add(cost.Key.ToString(), Math.Max(0f, Convert.ToSingle(cost.Value)));
            ReadWorkLedger(repair, "Cost", state.RepairRemaining);
            ReadWorkLedger(repair, "TotalCost", state.RepairTotal);
            ReadWorkLedger(repair, "UsedResources", state.RepairUsed);
            object container = GameBridge.Member(structure, "ResourcesContainer");
            IDictionary totals = GameBridge.Member(repair, "TotalCost") as IDictionary;
            if (totals != null) foreach (DictionaryEntry entry in totals)
                state.RepairCrates.Add(entry.Key.ToString(), Convert.ToInt32(InvokeOptional(container, "GetCratesCount", entry.Key) ?? 0));
            return state;
        }
        private static void ReadWorkLedger(object work, string field, Dictionary<string, int> ledger)
        {
            IDictionary source = GameBridge.Member(work, field) as IDictionary;
            if (source != null) foreach (DictionaryEntry entry in source) ledger.Add(entry.Key.ToString(), Convert.ToInt32(entry.Value));
        }
        private static List<NetMessage> Pack(List<State> states)
        {
            var packets = new List<NetMessage>();
            var bodies = new List<byte[]>(); var workforces = new List<byte[]>();
            int bytes = 4;
            foreach (State s in states)
            {
                // The workforce is an independent extension: a production/repair-only
                // snapshot never fabricates an empty authoritative worker roster.
                var workforce = new NetWriter().Text(s.Key); NetWorkOrders.WriteStates(workforce, s.Workforce);
                byte[] body = EncodeBody(s), workers = workforce.Build();
                int entryBytes = checked(body.Length + workers.Length);
                if ((long)entryBytes + 4 >= NetLink.MaxFrameBytes)
                    throw new InvalidOperationException("Native structure workforce exceeds the transport frame limit");
                if (bodies.Count > 0 && (bodies.Count >= BatchSize || (long)bytes + entryBytes > PreferredPacketBytes))
                { packets.Add(PackBatch(bodies, workforces, bytes)); bodies.Clear(); workforces.Clear(); bytes = 4; }
                bodies.Add(body); workforces.Add(workers); bytes += entryBytes;
            }
            if (bodies.Count > 0) packets.Add(PackBatch(bodies, workforces, bytes));
            return packets;
        }
        private static byte[] EncodeBody(State s)
        {
            var writer = new NetWriter().Text(s.Key).Text(s.Draft).Bool(s.HasProduction).Text(s.Current).Text(s.Next)
                .F32(s.Time).F32(s.ProductionProgress).F32(s.ProductionLimit).U8(s.RepairState)
                .F32(s.RepairProgress).Bool(s.CanCancel).F32(s.Hp).U16((ushort)s.RepairCosts.Count);
            foreach (var cost in s.RepairCosts) writer.Text(cost.Key).F32(cost.Value);
            PackWorkLedger(writer, s.RepairRemaining); PackWorkLedger(writer, s.RepairTotal); PackWorkLedger(writer, s.RepairUsed);
            PackWorkLedger(writer, s.RepairCrates); return writer.Build();
        }
        private static NetMessage PackBatch(List<byte[]> bodies, List<byte[]> workforces, int bytes)
        {
            using (var stream = new MemoryStream(bytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((ushort)bodies.Count); foreach (byte[] body in bodies) writer.Write(body);
                writer.Write((ushort)workforces.Count); foreach (byte[] workforce in workforces) writer.Write(workforce);
                writer.Flush(); return new NetMessage(NetMsg.StructureState, stream.ToArray());
            }
        }
        private static void PackWorkLedger(NetWriter writer, Dictionary<string, int> ledger)
        { writer.U16((ushort)ledger.Count); foreach (var entry in ledger) writer.Text(entry.Key).I32(entry.Value); }
        private static void DecodeWorkLedger(NetReader reader, Type resourceType, Dictionary<string, int> ledger)
        {
            int count = reader.U16();
            if (count > MaxRepairResources) throw new InvalidOperationException("too many repair work resources");
            for (int n = 0; n < count; n++)
            {
                string resource = reader.Text(); int amount = reader.I32();
                if (string.IsNullOrEmpty(resource) || resource.Length > 128 || resourceType == null
                    || !Enum.IsDefined(resourceType, resource) || amount < 0 || ledger.ContainsKey(resource))
                    throw new InvalidOperationException("invalid repair work resource");
                ledger.Add(resource, amount);
            }
        }
        public static void Receive(NetMessage message)
        {
            if (!IsActive() || !IsGuest() || message == null || message.Type != NetMsg.StructureState) return;
            List<State> decoded = Decode(message);
            int additions = 0;
            foreach (State s in decoded)
                if (!Removed.ContainsKey(s.Key) && !Pending.ContainsKey(s.Key)) additions++;
            if (additions > MaxStates - Pending.Count) throw new InvalidOperationException("too many pending structures");
            foreach (State s in decoded)
            {
                if (Removed.ContainsKey(s.Key)) continue;
                if (!Pending.ContainsKey(s.Key))
                    PendingKeys.Enqueue(s.Key);
                Pending[s.Key] = s;
            }
        }

        public static NetMessage FilterFor(NetMessage message, Func<string, bool> include,
                                           Action<string> included = null)
        {
            if (message == null || message.Type != NetMsg.StructureState) return null;
            List<State> kept = Decode(message).FindAll(s => include != null && include(s.Key));
            if (included != null) foreach (State state in kept) included(state.Key);
            List<NetMessage> packets = Pack(kept);
            return packets.Count == 0 ? null : packets[0];
        }

        private static List<State> Decode(NetMessage message)
        {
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
                    || s.RepairState > 4 || !Finite(s.Time) || s.Time < 0f || !Finite(s.ProductionProgress) || s.ProductionProgress < 0f
                    || !Finite(s.ProductionLimit) || s.ProductionLimit < -1f
                    || !Finite(s.RepairProgress) || s.RepairProgress < 0f || s.RepairProgress > 1f || !Finite(s.Hp) || s.Hp < 0f)
                    throw new InvalidOperationException("invalid structure state");
                int repairResources = reader.U16();
                if (repairResources > MaxRepairResources) throw new InvalidOperationException("too many repair resources");
                Type resourceType = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
                for (int n = 0; n < repairResources; n++)
                {
                    string resource = reader.Text(); float amount = reader.F32();
                    if (string.IsNullOrEmpty(resource) || resource.Length > 128 || resourceType == null
                        || !Enum.IsDefined(resourceType, resource) || !Finite(amount) || amount < 0f
                        || s.RepairCosts.ContainsKey(resource))
                        throw new InvalidOperationException("invalid repair resource");
                    s.RepairCosts.Add(resource, amount);
                }
                DecodeWorkLedger(reader, resourceType, s.RepairRemaining);
                DecodeWorkLedger(reader, resourceType, s.RepairTotal);
                DecodeWorkLedger(reader, resourceType, s.RepairUsed);
                DecodeWorkLedger(reader, resourceType, s.RepairCrates);
                if (s.RepairState != 2 && (s.RepairRemaining.Count > 0 || s.RepairTotal.Count > 0 || s.RepairUsed.Count > 0 || s.RepairCrates.Count > 0))
                    throw new InvalidOperationException("repair work without repairing state");
                foreach (var remaining in s.RepairRemaining)
                    if (!s.RepairTotal.ContainsKey(remaining.Key)) throw new InvalidOperationException("repair total missing");
                foreach (var used in s.RepairUsed)
                    if (!s.RepairTotal.ContainsKey(used.Key)) throw new InvalidOperationException("repair total missing");
                foreach (var crates in s.RepairCrates)
                    if (!s.RepairTotal.ContainsKey(crates.Key)) throw new InvalidOperationException("repair total missing");
                foreach (var total in s.RepairTotal)
                {
                    int remaining, used; s.RepairRemaining.TryGetValue(total.Key, out remaining); s.RepairUsed.TryGetValue(total.Key, out used);
                    if ((long)remaining + used != total.Value) throw new InvalidOperationException("inconsistent repair work resources");
                }
                decoded.Add(s);
            }
            if (reader.HasMore())
            {
                int workStructures = reader.U16();
                if (workStructures != decoded.Count) throw new InvalidOperationException("invalid workforce structure count");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < workStructures; i++)
                {
                    string key = reader.Text(); State target = decoded.Find(s => s.Key == key);
                    if (target == null || !keys.Add(key)) throw new InvalidOperationException("invalid workforce structure");
                    target.Workforce = NetWorkOrders.ReadStates(reader);
                }
            }
            if (reader.HasMore()) throw new InvalidOperationException("unexpected structure state tail");
            var incoming = new HashSet<string>(StringComparer.Ordinal);
            foreach (State s in decoded)
                if (!incoming.Add(s.Key)) throw new InvalidOperationException("duplicate structure state");
            return decoded;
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
                if (string.IsNullOrEmpty(key) || ambiguous.Contains(key) || Removed.ContainsKey(key)) continue;
                if (CandidateIndex.ContainsKey(key)) { CandidateIndex.Remove(key); ambiguous.Add(key); continue; }
                CandidateIndex[key] = structure;
            }
            candidates.AddRange(CandidateIndex.Values);
            _candidates = candidates;
            NetWorkOrders.Prune(CandidateIndex);
            var retired = new List<string>();
            foreach (string key in Last.Keys) if (!CandidateIndex.ContainsKey(key)) retired.Add(key);
            foreach (string key in retired) Last.Remove(key);
            retired.Clear();
            foreach (string key in RepairDisplays.Keys) if (!CandidateIndex.ContainsKey(key)) retired.Add(key);
            foreach (string key in retired) RepairDisplays.Remove(key);
        }
        private static bool Apply(object structure, State state)
        {
            if (Id(GameBridge.Member(structure, "Draft")) != state.Draft) return false;
            _mirror++;
            try
            {
                object originalWork = GameBridge.Member(structure, "ProductionWork");
                bool refreshProduction = false;
                ApplyRepairCosts(structure, state);
                object health = GameBridge.Member(structure, "Health");
                float max = Number(health, "MaxHp");
                if (health != null) Invoke(health, "SetHp", max > 0f ? Math.Min(max, state.Hp) : state.Hp);
                object machine = GameBridge.Member(structure, "StateMachine");
                string desired = state.RepairState == 2 ? "Repairing" : state.RepairState == 3 ? "Ruined"
                    : state.RepairState == 4 ? "Depleted" : "Completed";
                if (state.RepairState != 0 && Flag(machine, "IsConstructing")) CompleteReplicaConstruction(structure);
                bool needsProduction = state.HasProduction && state.RepairState != 0
                    && GameBridge.Member(structure, "ProductionWork") == null;
                if (state.RepairState != 0 && (state.RepairState != 2 || needsProduction) && Flag(machine, "IsRepairing"))
                {
                    // Native repair deletion owns its transition and event unsubscription.
                    // The guest never consumes these resources, and must not refund a prior local copy.
                    object previous = GameBridge.Member(structure, "RepairWork");
                    IDictionary used = GameBridge.Member(previous, "UsedResources") as IDictionary;
                    if (used != null) used.Clear();
                    NetWorkOrders.ClearReplicaWorkers(previous);
                    Invoke(previous, "DeleteWork");
                }
                // A native saved ruined/repairing structure may not retain its deleted production work.
                if (needsProduction && GameBridge.Member(structure, "ProductionWork") == null)
                    ChangeState(machine, "Completed");
                if (state.RepairState != 0 && !IsState(machine, desired)) ChangeState(machine, desired);
                object repair = GameBridge.Member(structure, "RepairWork");
                if (state.RepairState == 2)
                {
                    if (repair == null) return false;
                    ApplyWorkLedger(repair, "Cost", state.RepairRemaining);
                    ApplyWorkLedger(repair, "TotalCost", state.RepairTotal);
                    ApplyWorkLedger(repair, "UsedResources", state.RepairUsed);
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
                ApplyRepairCosts(structure, state);
                if (health != null) Invoke(health, "SetHp", max > 0f ? Math.Min(max, state.Hp) : state.Hp);
                if (state.RepairState == 2)
                    RepairDisplays[state.Key] = new RepairPresentation { Structure = structure, Work = repair, State = state };
                else RepairDisplays.Remove(state.Key);
                RefreshPanels(structure, refreshProduction);
                return NetWorkOrders.Apply(structure, state.Workforce);
            }
            catch (Exception e) { ModPackLog.Warn("structure mirror: " + e.Message); return false; }
            finally { _mirror--; }
        }
        private static void CompleteReplicaConstruction(object structure)
        {
            object work = GameBridge.Member(structure, "BuildStructureWork");
            if (work == null) throw new InvalidOperationException("replica construction work missing");
            // Restore completion without BuildImmediately's obstacle removal, health/resource
            // callbacks and paid-work completion events. The virtual callback still owns
            // Gate animation, Tower capacity and Farmland's crop-progress subscription.
            IDictionary used = GameBridge.Member(work, "UsedResources") as IDictionary;
            if (used != null) used.Clear();
            NetWorkOrders.ClearReplicaWorkers(work);
            Invoke(work, "SetProgress", 1f, true);
            Write(work, "_isDone", true);
            Invoke(structure, "OnConstructionDone", work);
        }
        private static void ApplyRepairCosts(object structure, State state)
        {
            IDictionary costs = InvokeOptional(structure, "GetRepairCost") as IDictionary;
            if (costs == null)
            { if (state.RepairCosts.Count > 0) throw new InvalidOperationException("repair ledger missing"); return; }
            Type resourceType = costs.GetType().GetGenericArguments()[0];
            costs.Clear();
            foreach (var cost in state.RepairCosts) costs.Add(Enum.Parse(resourceType, cost.Key), cost.Value);
        }
        private static void ApplyWorkLedger(object work, string field, Dictionary<string, int> ledger)
        {
            IDictionary target = GameBridge.Member(work, field) as IDictionary;
            if (target == null)
            { if (ledger.Count > 0) throw new InvalidOperationException("repair work ledger missing: " + field); return; }
            Type resourceType = target.GetType().GetGenericArguments()[0];
            target.Clear(); foreach (var entry in ledger) target.Add(Enum.Parse(resourceType, entry.Key), entry.Value);
        }
        private static bool IsState(object machine, string state)
        {
            object kind = GameBridge.Member(GameBridge.Member(machine, "CurrentState"), "StateType");
            return kind != null ? kind.ToString() == state : Flag(machine, "Is" + state);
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
                // This only raises ResourceUsed for the panel; it never spends construction resources.
                InvokeOptional(repair, "ForceResourcesUpdate");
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
        private static List<object> Structures(bool ownedOnly = true)
        {
            var result = new List<object>(); var seen = new HashSet<object>();
            if (Snapshot != null) { CollectOwned(Snapshot(), result, seen, ownedOnly); return result; }
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            foreach (string field in Controllers)
            {
                object controller = GameBridge.Member(router, field);
                if (controller == null && field == "BuildingsController") controller = GameBridge.Resolve("Controllers.BuildingsController");
                // Native Buildings includes the whole city. Its ID dictionary also retains
                // construction, repair and ruin states that AdaptedBuildings deliberately drops.
                IDictionary indexed = field == "BuildingsController"
                    ? GameBridge.Member(controller, "BuildingsToId") as IDictionary : null;
                if (indexed != null)
                { CollectIndexedBuildings(indexed, result, seen, ownedOnly); continue; }
                IEnumerable items = (GameBridge.Member(controller, "Objects") ?? GameBridge.Member(controller, "Buildings")
                    ?? GameBridge.Member(controller, "Gates") ?? GameBridge.Member(controller, "Poles")) as IEnumerable;
                CollectOwned(items, result, seen, ownedOnly);
            }
            return result;
        }
        private static void CollectIndexedBuildings(IDictionary indexed, List<object> result, HashSet<object> seen, bool ownedOnly)
        {
            Dictionary<string, string> owners = NetCoop.ExportStructureOwners();
            foreach (NetBases.Base home in NetBases.All)
                if (!string.IsNullOrEmpty(home.Key) && !owners.ContainsKey(home.Key)) owners.Add(home.Key, home.Owner);
            foreach (string key in owners.Keys)
            {
                if (ownedOnly && result.Count >= MaxStates) break;
                long id; if (!long.TryParse(key, out id)) continue;
                object structure = indexed[id];
                // The baseline iterator performs ownership/ID reflection after its own
                // per-frame yield; collecting references here must not bypass that budget.
                if (GameBridge.Alive(structure) && (!ownedOnly || NetCoop.OwnerOfStructure(structure) != null)
                    && seen.Add(structure)) result.Add(structure);
            }
        }
        internal static object FindOwnedStructure(string key)
        { RefreshCandidates(); object structure; return CandidateIndex.TryGetValue(key, out structure) && GameBridge.Alive(structure) ? structure : null; }
        internal static List<object> PowerStructures()
        {
            // Electricity mirrors every player-owned structure, including placeable
            // generators and poles that do not have production/repair work.
            return Structures(false);
        }
        internal static IReadOnlyList<object> PowerCandidates()
        {
            RefreshCandidates();
            return _candidates;
        }
        internal static void PublishWorkChanges(object source, bool all)
        {
            if (Broadcast == null) return;
            var changed = new List<State>();
            RefreshCandidates();
            foreach (object structure in _candidates)
            {
                if (!ReferenceEquals(structure, source) && (!all || NetCoop.OwnerOfStructure(structure) != NetCoop.CurrentOwner
                    || Id(GameBridge.Member(structure, "Draft")) != Id(GameBridge.Member(source, "Draft")))) continue;
                State state = Describe(structure), previous;
                if (state != null && (!Last.TryGetValue(state.Key, out previous) || Changed(state, previous)))
                { changed.Add(state); Remember(state); }
            }
            foreach (NetMessage message in Pack(changed)) Broadcast(message);
        }
        private static void CollectOwned(IEnumerable items, List<object> result, HashSet<object> seen, bool ownedOnly)
        {
            if (items == null) return;
            foreach (object item in items)
            {
                if (ownedOnly && result.Count >= MaxStates) break;
                if (GameBridge.Alive(item) && (!ownedOnly || NetCoop.OwnerOfStructure(item) != null) && seen.Add(item)) result.Add(item);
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
            return target == null ? null : GameBridge.Method(target.GetType(), name, count);
        }
        private static object Invoke(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); if (method == null) throw new MissingMethodException(name); return method.Invoke(target, args); }
        private static object InvokeOptional(object target, string name, params object[] args)
        { MethodInfo method = Method(target, name, args.Length); return method == null ? null : method.Invoke(target, args); }
        private static FieldInfo Field(object target, string name)
        {
            return target == null ? null : GameBridge.DeclaredField(target.GetType(), name);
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
