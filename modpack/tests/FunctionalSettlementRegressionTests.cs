using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;

internal static class FunctionalSettlementRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    // ResourcesContainer.AddResource rejects the entire deposit when capacity is insufficient.
    private sealed class LimitedContainer
    {
        public readonly Dictionary<ResourceID, float> Stock = new Dictionary<ResourceID, float>();
        public float Capacity = 1000f;
        public float GetResourceQuantity(ResourceID id)
        { float value; return Stock.TryGetValue(id, out value) ? value : 0f; }
        public bool TryRemoveResource(ResourceID id, float amount, bool removeAllIfNeed)
        {
            float have = GetResourceQuantity(id);
            if (amount <= 0f || have < amount) return false;
            Stock[id] = have - amount; return true;
        }
        public bool AddResource(ResourceID id, float amount, ResourceAddReason reason)
        {
            float total = 0f; foreach (float value in Stock.Values) total += value;
            if (total + amount > Capacity) return false;
            ForceAddResource(id, amount, reason); return true;
        }
        public void ForceAddResource(ResourceID id, float amount, ResourceAddReason reason)
        { Stock[id] = GetResourceQuantity(id) + amount; }
    }

    private sealed class Purses : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private readonly IDictionary _purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        private readonly Dictionary<object, object> _old = new Dictionary<object, object>();
        public readonly LimitedContainer Sender = new LimitedContainer();
        public readonly LimitedContainer Receiver = new LimitedContainer();
        public Purses()
        {
            foreach (DictionaryEntry item in _purses) _old[item.Key] = item.Value;
            _purses.Clear();
            Set("_resourceIdType", typeof(ResourceID));
            Set("_getQuantity", typeof(LimitedContainer).GetMethod("GetResourceQuantity"));
            Set("_tryRemove", typeof(LimitedContainer).GetMethod("TryRemoveResource"));
            Set("_add", typeof(LimitedContainer).GetMethod("AddResource"));
            Set("_forceAdd", typeof(LimitedContainer).GetMethod("ForceAddResource"));
            Set("_typesResolved", false);
            Add("p1", Sender); Add("p2", Receiver);
        }
        private void Set(string name, object value)
        {
            FieldInfo field = typeof(NetTreasury).GetField(name, Hidden);
            _saved[field] = field.GetValue(null); field.SetValue(null, value);
        }
        private void Add(string owner, LimitedContainer container)
        {
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(type, true);
            type.GetField("Native").SetValue(seat, true);
            type.GetField("Container").SetValue(seat, container);
            _purses[owner] = seat;
        }
        public void Dispose()
        {
            _purses.Clear(); foreach (var item in _old) _purses[item.Key] = item.Value;
            foreach (var item in _saved) item.Key.SetValue(null, item.Value);
            NetCoop.Exit();
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var snapshot = NetTrade.Snapshot; var move = NetTrade.OrderMove; var notice = NetTrade.OnEvent;
        var ready = NetTradeConsent.IsReady; var changed = NetTradeConsent.OnChanged; NetTradeConsent.OnChanged = null;
        try
        {
            TransferCapacity(check);
            ConvoyCapacity(check);
            CarrierAvailability(check);
            AuthoritativeRecall(check);
            RecallAfterLoad(check);
            EarnedRewards(check);
            RaidLiveness(check);
            HostMovementRouting(check);
        }
        finally
        {
            NetTrade.Reset(); NetBases.Reset(); NetCoop.ResetSaveState();
            NetTrade.Snapshot = snapshot; NetTrade.OrderMove = move; NetTrade.OnEvent = notice;
            NetTradeConsent.IsReady = ready; NetTradeConsent.OnChanged = changed;
        }
    }

    private static string AcceptedTrade(string owner, string target, string resource, float amount, string want, float wanted, int escort = 0)
    {
        while (NetPeerRegistry.Count < 4) NetPeerRegistry.Join("settlement-seat-" + NetPeerRegistry.Count);
        NetTradeConsent.IsReady = who => true;
        string id; string error = NetTradeConsent.Request(owner, target, resource, amount, want, wanted, escort, out id);
        return error ?? NetTradeConsent.Decide(target, id, NetTradeConsent.Decision.Accept);
    }

    private static void TransferCapacity(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState();
        using (var purses = new Purses())
        {
            purses.Sender.Stock[ResourceID.res_wood] = 100f;
            purses.Sender.Capacity = 0f; // Existing overflow must still be refundable.
            purses.Receiver.Capacity = 0f;
            NetCoop.Enter("p3");
            bool moved = NetCoop.MoveExact("p1", "p2", "res_wood", 20f);
            check("Functional settlement: a full recipient rejects an exact transfer without destroying sender stock",
                !moved && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 100f
                    && purses.Receiver.GetResourceQuantity(ResourceID.res_wood) == 0f,
                "moved=" + moved + " sender=" + purses.Sender.GetResourceQuantity(ResourceID.res_wood));
            purses.Sender.Stock[ResourceID.res_wood] = 100f;
            var loot = NetCoop.Transfer("p1", "p2", 0.5f, 20f);
            check("Functional settlement: a full raider cannot erase victim stock or report unpaid loot",
                loot.Count == 0 && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 100f,
                "loot entries=" + loot.Count + " victim=" + purses.Sender.GetResourceQuantity(ResourceID.res_wood));
            purses.Receiver.Capacity = 1000f;
            purses.Sender.Stock.Clear(); purses.Sender.Stock[ResourceID.res_grain] = 100f;
            loot = NetCoop.Transfer("p1", "p2", 0.5f, 20f);
            check("Functional settlement: raids include real stored resources beyond the five starting supplies",
                loot.ContainsKey("res_grain") && loot["res_grain"] == 20f
                    && purses.Sender.GetResourceQuantity(ResourceID.res_grain) == 80f
                    && purses.Receiver.GetResourceQuantity(ResourceID.res_grain) == 20f,
                "grain receiver=" + purses.Receiver.GetResourceQuantity(ResourceID.res_grain));
            purses.Sender.Stock.Clear(); purses.Sender.Stock[ResourceID.virt_corpse] = 100f;
            loot = NetCoop.Transfer("p1", "p2", 0.5f, 20f);
            check("Functional settlement: raids never transfer virtual services or corpse accounting as physical loot",
                loot.Count == 0 && purses.Sender.GetResourceQuantity(ResourceID.virt_corpse) == 100f,
                "virtual loot entries=" + loot.Count);
            check("Functional settlement: transfers preserve the caller colony and treasury context",
                NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3", NetCoop.CurrentOwner);
        }
    }

    private static void ConvoyCapacity(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetTrade.Reset(); NetBases.Reset();
        NetBases.Register("settlement-from", "p1", 0f, 0f, null);
        NetBases.Register("settlement-to", "p2", 500f, 0f, null);
        using (var purses = new Purses())
        {
            purses.Receiver.Stock[ResourceID.res_ammo] = 50f;
            purses.Receiver.Capacity = 50f;
            var group = new GroupState { Handle = 301, Members = 4, X = 500f };
            NetCoop.NoteSquadOwner(301, "p1");
            NetTrade.Snapshot = () => new List<GroupState> { group };
            NetTrade.OrderMove = delegate { };
            int deliveries = 0; NetTrade.OnEvent = (kind, item) => { if (kind == "returned" || kind == "delivered") deliveries++; };
            purses.Sender.Stock[ResourceID.res_wood] = 20f;
            string approval = AcceptedTrade("p1", "p2", "res_wood", 20f, "res_ammo", 10f);
            var convoy = NetTrade.All[0];
            NetCoop.Enter("p3"); NetTrade.Tick(100f); NetTrade.Tick(101f);
            check("Functional settlement: blocked outbound unloading keeps cargo and does not charge the recipient",
                approval == null && convoy.State == 0 && convoy.Leg == 1 && convoy.Cargo.ContainsKey("res_wood")
                    && convoy.Cargo["res_wood"] == 20f && purses.Receiver.GetResourceQuantity(ResourceID.res_ammo) == 50f
                    && deliveries == 0,
                "leg=" + convoy.Leg + " cargo=" + convoy.Cargo.Count + " ammo=" + purses.Receiver.GetResourceQuantity(ResourceID.res_ammo));
            group.X = 0f; NetTrade.Tick(102f);
            check("Functional settlement: a rejected exchange returns the sender goods and requires fresh consent",
                convoy.State == 1 && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 20f
                    && purses.Receiver.GetResourceQuantity(ResourceID.res_wood) == 0f, "returned original cargo");
            NetTrade.Reset(); deliveries = 0; purses.Receiver.Capacity = 1000f;
            approval = AcceptedTrade("p1", "p2", "res_wood", 20f, "res_ammo", 10f);
            convoy = NetTrade.All[0]; group.X = 500f; NetTrade.Tick(102f); NetTrade.Tick(102.5f);
            check("Functional settlement: freeing destination storage unloads once and starts the paid return leg",
                approval == null && convoy.Leg == 1 && convoy.Cargo.ContainsKey("res_ammo") && convoy.Cargo["res_ammo"] == 10f
                    && purses.Receiver.GetResourceQuantity(ResourceID.res_wood) == 20f
                    && purses.Receiver.GetResourceQuantity(ResourceID.res_ammo) == 40f,
                "wood=" + purses.Receiver.GetResourceQuantity(ResourceID.res_wood));
            purses.Sender.Capacity = 0f; group.X = 0f; NetTrade.Tick(103f);
            check("Functional settlement: blocked home unloading retains return cargo and never reports completion",
                convoy.State == 0 && convoy.Cargo.ContainsKey("res_ammo") && deliveries == 0,
                "state=" + convoy.State + " notices=" + deliveries);
            purses.Sender.Capacity = 1000f; NetTrade.Tick(104f); NetTrade.Tick(105f);
            check("Functional settlement: a retained return cargo is paid exactly once after storage becomes available",
                convoy.State == 1 && convoy.Cargo.Count == 0 && purses.Sender.GetResourceQuantity(ResourceID.res_ammo) == 10f
                    && deliveries == 1, "ammo=" + purses.Sender.GetResourceQuantity(ResourceID.res_ammo) + " notices=" + deliveries);
            check("Functional settlement: convoy unloading restores the enclosing player context",
                NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3", NetCoop.CurrentOwner);

            NetTrade.Reset(); purses.Sender.Stock.Clear(); purses.Receiver.Stock.Clear(); purses.Sender.Capacity = 10f;
            group.X = 0f;
            convoy = new NetTrade.Convoy { Id = 2, Owner = "p1", Target = "p2", Handle = 301, ToX = 500f, BornAt = 1f };
            convoy.Cargo["res_wood"] = 7f; convoy.Cargo["res_ammo"] = 9f;
            NetTrade.Import(new List<NetTrade.Convoy> { convoy }); NetTrade.Tick(110f); NetTrade.Tick(111f);
            purses.Sender.Capacity = 100f; NetTrade.Tick(112f); NetTrade.Tick(113f);
            check("Functional settlement: legacy cargo returns home and retries only undelivered resources",
                convoy.State == 1 && convoy.Cargo.Count == 0
                    && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 7f
                    && purses.Sender.GetResourceQuantity(ResourceID.res_ammo) == 9f
                    && purses.Receiver.GetResourceQuantity(ResourceID.res_wood) == 0f, "legacy cargo returns without recipient authorization");

            NetTrade.Reset(); NetBases.Reset(); purses.Sender.Stock.Clear(); group.X = 500f;
            convoy = new NetTrade.Convoy { Id = 3, Owner = "p1", Target = "p2", Handle = 301,
                ToX = 500f, Leg = 1, BornAt = 1f };
            convoy.Cargo["res_ammo"] = 10f;
            NetTrade.Import(new List<NetTrade.Convoy> { convoy }); NetTrade.Tick(120f); NetTrade.Tick(121f);
            check("Functional settlement: a return convoy cannot unload at a stale point after its headquarters is lost",
                convoy.State == 0 && convoy.Cargo.ContainsKey("res_ammo")
                    && purses.Sender.GetResourceQuantity(ResourceID.res_ammo) == 0f, "state=" + convoy.State);
            float destination = -1f; NetTrade.OrderMove = (handle, x, z) => destination = x;
            NetBases.Register("rebuilt-home", "p1", 1000f, 0f, null); NetTrade.Tick(122f);
            bool redirected = convoy.State == 0 && destination == 1000f && convoy.ToX == 1000f;
            group.X = 1000f; NetTrade.Tick(123f);
            check("Functional settlement: rebuilding headquarters redirects retained cargo before it can unload",
                redirected && convoy.State == 1 && purses.Sender.GetResourceQuantity(ResourceID.res_ammo) == 10f,
                "destination=" + destination + " ammo=" + purses.Sender.GetResourceQuantity(ResourceID.res_ammo));
        }
    }

    private static void CarrierAvailability(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetTrade.Reset(); NetBases.Reset();
        NetBases.Register("carrier-from", "p1", 0f, 0f, null);
        NetBases.Register("carrier-to", "p2", 500f, 0f, null);
        NetCoop.NoteSquadOwner(401, "p1"); NetCoop.NoteSquadOwner(402, "p1");
        var groups = new List<GroupState> { new GroupState { Handle = 401, Members = 0 },
            new GroupState { Handle = 402, Members = 4, X = 20f } };
        NetTrade.Snapshot = () => groups; NetTrade.OrderMove = delegate { }; NetTrade.OnEvent = null;
        NetCoop.Enter("p1"); NetTreasury.Set("res_wood", 100f);
        string first = AcceptedTrade("p1", "p2", "res_wood", 20f, "", 0f);
        check("Functional settlement: automatic convoy assignment skips an empty nearest squad",
            first == null && NetTrade.Count == 1 && NetTrade.All[0].Handle == 402,
            "chosen=" + (NetTrade.Count == 0 ? 0 : NetTrade.All[0].Handle));
        float afterFirst = NetCoop.Holdings("p1", "res_wood");
        string repeated = AcceptedTrade("p1", "p2", "res_wood", 20f, "", 0f);
        check("Functional settlement: a squad already carrying cargo cannot be booked for a second convoy",
            repeated != null && NetTrade.Count == 1 && NetCoop.Holdings("p1", "res_wood") == afterFirst,
            "refusal=" + repeated + " convoys=" + NetTrade.Count);
        NetTrade.Reset();
        NetTreasury.Set("res_wood", afterFirst);
        string invalid = AcceptedTrade("p1", "p2", "res_wood", 20f, "res_ammo", float.NaN);
        check("Functional settlement: nonfinite return amounts are rejected before dispatch charges any cargo",
            invalid != null && NetTrade.Count == 0 && NetCoop.Holdings("p1", "res_wood") == afterFirst,
            "refusal=" + invalid);

        groups[1].Id = "stable-settlement-carrier";
        string restoredDispatch = AcceptedTrade("p1", "p2", "res_wood", 20f, "", 0f, 402);
        var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetTrade.Convoy>>(
            Newtonsoft.Json.JsonConvert.SerializeObject(NetTrade.Export()));
        NetTrade.Reset(); NetTrade.Import(saved);
        NetCoop.NoteSquadOwner(402, "p2"); NetCoop.NoteSquadOwner(602, "p1");
        groups = new List<GroupState> { new GroupState { Id = "another-squad", Handle = 402, Members = 4, X = 500f },
            new GroupState { Id = "stable-settlement-carrier", Handle = 602, Members = 4, X = 250f } };
        float received = NetCoop.Holdings("p2", "res_wood");
        NetTrade.Tick(200f); NetTrade.Tick(201f);
        check("Functional settlement: saved convoys recover the stable squad identity after runtime handles change",
            restoredDispatch == null && NetTrade.Count == 1 && NetTrade.All[0].Handle == 602
                && NetTrade.All[0].State == 0 && NetCoop.Holdings("p2", "res_wood") == received,
            "handle=" + NetTrade.All[0].Handle + " state=" + NetTrade.All[0].State);
        groups[1].X = 0f; NetTrade.Tick(202f); NetTrade.Tick(203f);
        check("Functional settlement: restored real carrier returns goods after transport consent expires on load",
            NetTrade.All[0].State == 1 && NetCoop.Holdings("p2", "res_wood") == received
                && NetCoop.Holdings("p1", "res_wood") == afterFirst,
            "received=" + NetCoop.Holdings("p2", "res_wood"));
    }

    private sealed class MovingGroup
    {
        public int Moves; public string Owner; public UnityEngine.Vector3 Destination;
        public MovingOrders OrdersHandlers { get; }
        public MovingGroup() { OrdersHandlers = new MovingOrders(this); }
    }

    private sealed class MovingOrders
    {
        private readonly MovingGroup _group;
        public MovingOrders(MovingGroup group) { _group = group; }
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = false,
                              bool checkLoop = false, bool clearRelatedData = true)
        {
            var move = (Gameplay.Units.Orders.MoveOrder)order;
            _group.Moves++; _group.Owner = NetCoop.CurrentOwner; _group.Destination = move.Target;
        }
    }

    private static bool Accepted(NetMessage message)
    { var reader = new NetReader(message.Payload); reader.U16(); return reader.Bool(); }

    private static void AuthoritativeRecall(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetBases.Reset(); NetTrade.Reset();
        NetBases.Register("recall-home", "p1", 0f, 0f, null);
        NetCoop.NoteSquadOwner(55, "p1");
        NetTrade.Snapshot = () => new List<GroupState> { new GroupState { Handle = 55, Members = 4 } };
        var convoy = new NetTrade.Convoy { Id = 9, Owner = "p1", Target = "p2", Handle = 55, ToX = 500f };
        convoy.Cargo["res_wood"] = 7f; NetTrade.Import(new List<NetTrade.Convoy> { convoy });
        int moves = 0; NetTrade.OrderMove = (handle, x, z) => { if (handle == 55 && x == 0f) moves++; };
        var command = new NetMessage(NetMsg.Command, new NetWriter().U16(320).U8(23).Build());
        NetCoop.Enter("p3"); bool outsider = Accepted(NetCmd.Execute(command, new NetCmd.Env()));
        check("Functional settlement: an unrelated player cannot recall another colony's convoy",
            !outsider && convoy.Leg == 0 && moves == 0, "outsider accepted=" + outsider);
        NetCoop.Enter("p1"); bool mine = Accepted(NetCmd.Execute(command, new NetCmd.Env()));
        check("Functional settlement: the host can authorize a guest recall without any local guest convoy table",
            mine && convoy.Leg == 1 && convoy.ToX == 0f && convoy.Cargo["res_wood"] == 7f && moves == 1,
            "accepted=" + mine + " moves=" + moves);
    }

    private static void RecallAfterLoad(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetBases.Reset(); NetTrade.Reset();
        NetBases.Register("restored-home", "p1", 0f, 0f, null);
        var convoy = new NetTrade.Convoy { Id = 10, Owner = "p1", Target = "p2",
            Handle = 55, CarrierId = "recall-real", ToX = 500f };
        convoy.Cargo["res_wood"] = 7f;
        NetTrade.Import(new List<NetTrade.Convoy> { convoy });
        var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetTrade.Convoy>>(
            Newtonsoft.Json.JsonConvert.SerializeObject(NetTrade.Export()));
        NetTrade.Reset(); NetTrade.Import(saved); convoy = NetTrade.All[0];
        NetCoop.NoteSquadOwner(55, "p1"); NetCoop.NoteSquadOwner(77, "p1");
        var groups = new List<GroupState> { new GroupState { Id = "another-squad", Handle = 55, Members = 4 },
            new GroupState { Id = "recall-real", Handle = 77, Members = 4 } };
        NetTrade.Snapshot = () => groups;
        int moved = 0, calls = 0;
        NetTrade.OrderMove = (handle, x, z) => { moved = handle; calls++; };
        bool recalled = NetTrade.Cancel("p2", convoy.Id);
        check("Functional settlement: recall immediately after loading resolves the stable carrier before moving",
            recalled && moved == 77 && convoy.Handle == 77 && convoy.Leg == 1 && calls == 1,
            "moved=" + moved + " handle=" + convoy.Handle);

        convoy.Leg = 0; convoy.ToX = 500f;
        NetCoop.NoteSquadOwner(77, "p3");
        bool captured = NetTrade.Cancel("p1", convoy.Id);
        check("Functional settlement: recall never moves a carrier that now belongs to another colony",
            !captured && calls == 1 && convoy.Leg == 0 && convoy.Cargo["res_wood"] == 7f,
            "accepted=" + captured + " moves=" + calls);
        NetCoop.NoteSquadOwner(77, "p1"); groups[1].Members = 0;
        convoy.Leg = 0; convoy.ToX = 500f;
        bool empty = NetTrade.Cancel("p1", convoy.Id);
        check("Functional settlement: an empty carrier cannot produce a successful recall receipt",
            !empty && calls == 1 && convoy.Leg == 0, "accepted=" + empty + " moves=" + calls);
        groups[1].Members = 4;
        convoy.Leg = 0; convoy.ToX = 500f;
        NetTrade.OrderMove = delegate { throw new InvalidOperationException("native movement unavailable"); };
        bool refused = NetTrade.Cancel("p1", convoy.Id);
        check("Functional settlement: rejected native recall keeps the original route and cargo",
            !refused && convoy.Leg == 0 && convoy.ToX == 500f && convoy.Cargo["res_wood"] == 7f,
            "accepted=" + refused + " destination=" + convoy.ToX);
    }

    private static void EarnedRewards(Action<string, bool, string> check)
    {
        var complete = NetObjective.OnComplete; var contribute = NetObjective.OnContribute;
        try
        {
            NetCoop.ResetSaveState(); NetPeerRegistry.Reset(); NetObjective.Reset();
            NetPeerRegistry.Join("host"); NetPeerRegistry.Join("first"); NetPeerRegistry.Join("second");
            NetPeerRegistry.Leave("p0"); NetObjective.OnComplete = null; NetObjective.OnContribute = null;
            using (var purses = new Purses())
            {
                purses.Sender.Stock[ResourceID.res_food_rations] = 100f;
                purses.Sender.Capacity = purses.Receiver.Capacity = 0f;
                NetCoop.Enter("p3"); NetObjective.Begin(10, 2, 0);
                string refusal = NetObjective.Contribute("p1", 80f);
                check("Functional settlement: earned shared objective rewards reach every active player even with full storage",
                    refusal == null && NetObjective.Completed == 1
                        && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 30f
                        && purses.Receiver.GetResourceQuantity(ResourceID.res_wood) == 30f,
                    "wood=" + purses.Sender.GetResourceQuantity(ResourceID.res_wood) + "/" + purses.Receiver.GetResourceQuantity(ResourceID.res_wood));
                typeof(NetPatches).GetMethod("PayMilestone", Hidden).Invoke(null,
                    new object[] { new[] { "res_ammo", "7" } });
                check("Functional settlement: earned milestone rewards use the native guaranteed reward path",
                    purses.Sender.GetResourceQuantity(ResourceID.res_ammo) == 7f
                        && purses.Receiver.GetResourceQuantity(ResourceID.res_ammo) == 7f,
                    "ammo=" + purses.Sender.GetResourceQuantity(ResourceID.res_ammo) + "/" + purses.Receiver.GetResourceQuantity(ResourceID.res_ammo));
                check("Functional settlement: room reward payouts preserve the enclosing command identity",
                    NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3", NetCoop.CurrentOwner);
                NetCoop.Enter("p1");
                purses.Sender.Stock[ResourceID.res_wood] = 30f;
                check("Functional settlement: ordinary trade deposits still enforce capacity after guaranteed rewards",
                    !NetCoop.Gain("res_wood", 1f) && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 30f,
                    "ordinary deposits must not gain the earned-reward exception");
            }
        }
        finally
        {
            NetObjective.Reset(); NetPeerRegistry.Reset();
            NetObjective.OnComplete = complete; NetObjective.OnContribute = contribute;
        }
    }

    private static void RaidLiveness(Action<string, bool, string> check)
    {
        var snapshot = NetPvp.Snapshot; var onRaid = NetPvp.OnRaid;
        bool enabled = NetPvp.Enabled; float interval = NetPvp.IntervalSec;
        try
        {
            NetCoop.ResetSaveState(); NetBases.Reset(); NetPeerRegistry.Reset(); NetPact.Reset();
            NetPeerRegistry.Join("host"); NetPeerRegistry.Join("victim"); NetPeerRegistry.Join("raider");
            NetPact.SetTruce("p1", "p2", false);
            NetBases.Register("raid-victim", "p1", 0f, 0f, null);
            NetCoop.NoteSquadOwner(991, "p2");
            var group = new GroupState { Handle = 991, Members = 0 };
            NetPvp.Reset(); NetPvp.Enabled = true; NetPvp.IntervalSec = 1f; NetPvp.OnRaid = null;
            NetPvp.Snapshot = () => new List<GroupState> { group };
            using (var purses = new Purses())
            {
                purses.Sender.Stock[ResourceID.res_wood] = 100f;
                NetPvp.Tick(500f); int dead = NetPvp.Tick(501f);
                check("Functional settlement: an empty squad cannot continue looting while it awaits native cleanup",
                    dead == 0 && purses.Sender.GetResourceQuantity(ResourceID.res_wood) == 100f,
                    "raids=" + dead + " stock=" + purses.Sender.GetResourceQuantity(ResourceID.res_wood));
                purses.Sender.Stock[ResourceID.res_wood] = 100f; purses.Receiver.Stock.Clear();
                group.Members = 4; int alive = NetPvp.Tick(502f);
                check("Functional settlement: a living hostile squad can still raid through the corrected settlement path",
                    alive == 1 && purses.Sender.GetResourceQuantity(ResourceID.res_wood) < 100f
                        && purses.Receiver.GetResourceQuantity(ResourceID.res_wood) > 0f, "raids=" + alive);
            }
        }
        finally
        {
            NetPvp.Reset(); NetPvp.Snapshot = snapshot; NetPvp.OnRaid = onRaid;
            NetPvp.Enabled = enabled; NetPvp.IntervalSec = interval;
            NetBases.Reset(); NetPeerRegistry.Reset(); NetPact.Reset();
        }
    }

    private static void HostMovementRouting(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetWorld) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        try
        {
            NetCoop.ResetSaveState(); NetTrade.Reset(); NetBases.Reset();
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
            typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, "p0");
            typeof(NetWorld).GetField("_bound", Hidden).SetValue(null, true);
            var group = new MovingGroup(); int handle = NetHost.HandleOf(group);
            NetCoop.NoteSquadOwner(handle, "p2");
            NetBases.Register("route-from", "p2", 0f, 0f, null);
            NetBases.Register("route-to", "p3", 500f, 0f, null);
            NetTrade.Snapshot = () => new List<GroupState> { new GroupState { Handle = handle, Members = 4 } };
            NetTrade.OnEvent = null;
            NetCoop.Enter("p2"); NetTreasury.Set("res_wood", 100f);
            string refusal = AcceptedTrade("p2", "p3", "res_wood", 20f, "", 0f);
            check("Functional settlement: the installed host bridge moves a guest convoy as its real owner",
                refusal == null && group.Moves == 1 && group.Owner == "p2" && group.Destination.x == 500f,
                "moves=" + group.Moves + " owner=" + group.Owner + " refusal=" + refusal);
            check("Functional settlement: nested convoy routing restores the originating command identity",
                NetCoop.CurrentOwner == "p2" && NetTreasury.CurrentOwner == "p2", NetCoop.CurrentOwner);
            if (NetTrade.Count > 0) NetTrade.Cancel("p2", NetTrade.All[0].Id);
            check("Functional settlement: recalling a guest convoy keeps the guest movement authority",
                group.Moves == 2 && group.Owner == "p2" && group.Destination.x == 0f, "moves=" + group.Moves);
            NetTrade.Reset(); typeof(NetWorld).GetField("_bound", Hidden).SetValue(null, false);
            NetCoop.Enter("p2"); float before = NetCoop.Holdings("p2", "res_wood");
            refusal = AcceptedTrade("p2", "p3", "res_wood", 20f, "", 0f);
            check("Functional settlement: a missing native movement bridge refuses dispatch and restores loaded goods",
                refusal != null && NetTrade.Count == 0 && NetCoop.Holdings("p2", "res_wood") == before,
                "refusal=" + refusal + " wood=" + NetCoop.Holdings("p2", "res_wood"));
        }
        finally
        {
            NetPatches.RemoveAll(); NetCoop.ResetSaveState(); NetTrade.Reset(); NetBases.Reset();
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
        }
    }
}
