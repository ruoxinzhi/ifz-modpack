using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;

internal static class FullAuditTradeConsentRegressionTests
{
    private static void LegacyDispatch(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetBases.Reset(); NetTrade.Reset();
        NetBases.Register("consent-source", "p1", 0f, 0f, null);
        NetBases.Register("consent-target", "p2", 500f, 0f, null);
        NetCoop.BindSquad(9101, "p1");
        NetCoop.Enter("p1"); NetTreasury.Set("res_wood", 100f);
        NetCoop.Enter("p2"); NetTreasury.Set("res_ammo", 100f);
        var carrier = new GroupState { Handle = 9101, Id = "consent-carrier", Members = 4 };
        NetTrade.Snapshot = () => new List<GroupState> { carrier };
        NetTrade.OrderMove = delegate { }; NetTrade.OnEvent = null;
        string error = NetTrade.Dispatch("p1", "p2", "res_wood", 20f, "res_ammo", 10f, 9101);
        carrier.X = 500f; NetTrade.Tick(100f); NetTrade.Tick(101f);
        check("Trade consent: the original public dispatch cannot bypass recipient authorization",
            error != null && NetTrade.Count == 0 && NetCoop.Holdings("p1", "res_wood") == 100f
                && NetCoop.Holdings("p2", "res_ammo") == 100f,
            "refusal=" + error + " convoys=" + NetTrade.Count + " senderWood="
                + NetCoop.Holdings("p1", "res_wood") + " targetAmmo=" + NetCoop.Holdings("p2", "res_ammo"));
        NetTrade.Reset(); NetCoop.ResetSaveState(); NetBases.Reset();
        NetTrade.Snapshot = null; NetTrade.OrderMove = null; NetTrade.OnEvent = null;
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var ready = NetTradeConsent.IsReady; var changed = NetTradeConsent.OnChanged;
        var snapshot = NetTrade.Snapshot; var move = NetTrade.OrderMove; var report = NetTrade.OnEvent;
        try { RunCases(check); }
        finally
        {
            NetTradeConsent.IsReady = ready; NetTradeConsent.OnChanged = changed;
            NetTrade.Snapshot = snapshot; NetTrade.OrderMove = move; NetTrade.OnEvent = report;
        }
    }

    private static void RunCases(Action<string, bool, string> check)
    {
        LegacyDispatch(check);
        Case(check, "proposal reserves neither inventory nor escort", f =>
        {
            string id = f.Offer(), second;
            string error = NetTradeConsent.Request("p1", "p3", "res_wood", 10f, "", 0f, 9101, out second);
            return id != null && error == null && second != null && NetTrade.Count == 0 && f.Moves == 0
                && f.Sender.Wood == 100f && f.Target.Ammo == 100f && NetTradeConsent.PendingCount == 2;
        });
        Case(check, "only target accepts immutable terms despite edited snapshots", f =>
        {
            string id = f.Offer(); var copy = NetTradeConsent.SnapshotFor("p2")[0]; copy.GiveAmount = 90f; copy.WantAmount = 100f;
            bool denied = NetTradeConsent.Decide("p1", id, NetTradeConsent.Decision.Accept) != null
                && NetTradeConsent.Decide("p3", id, NetTradeConsent.Decision.Accept) != null;
            string error = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept); f.AtTarget(); f.AtHome();
            return denied && error == null && f.Sender.Wood == 80f && f.Target.Wood == 20f && f.Target.Ammo == 90f && f.Sender.Ammo == 10f;
        });
        Case(check, "accept consumes ID before native callbacks and refuses replay", f =>
        {
            string id = f.Offer(), replay = null;
            f.Sender.OnResourcesUpdated += () => replay = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept);
            string accepted = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept);
            return accepted == null && replay != null && NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null
                && NetTrade.Count == 1 && f.Sender.Wood == 80f && f.Moves == 1;
        });
        Case(check, "reject belongs to target and cancel belongs to sender", f =>
        {
            string id = f.Offer();
            bool wrong = NetTradeConsent.Decide("p1", id, NetTradeConsent.Decision.Reject) != null
                && NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Cancel) != null
                && NetTradeConsent.Decide("p3", id, NetTradeConsent.Decision.Cancel) != null;
            bool rejected = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Reject) == null; id = f.Offer();
            return wrong && rejected && NetTradeConsent.Decide("p1", id, NetTradeConsent.Decision.Cancel) == null
                && NetTradeConsent.PendingCount == 0 && NetTrade.Count == 0 && f.Sender.Wood == 100f;
        });
        Case(check, "offline or unsynchronized participants cannot propose or accept", f =>
        {
            f.Ready.Remove("p2"); string id;
            bool notReady = NetTradeConsent.Request("p1", "p2", "res_wood", 20f, "res_ammo", 10f, 0, out id) != null;
            f.Ready.Add("p2"); id = f.Offer(); NetPeerRegistry.Leave("p2");
            return notReady && NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null
                && NetTradeConsent.PendingCount == 0 && NetTrade.Count == 0 && f.Sender.Wood == 100f;
        });
        Case(check, "unscaled expiry survives paused simulation and resume requires a fresh offer", f =>
        {
            string old = f.Offer(); UnityEngine.Time.unscaledTime = 161f; NetTradeConsent.Tick(161f);
            bool expired = NetTradeConsent.Decide("p2", old, NetTradeConsent.Decision.Accept) != null; string next = f.Offer();
            return expired && next != old && NetTradeConsent.Decide("p2", next, NetTradeConsent.Decision.Accept) == null && f.Sender.Wood == 80f;
        });
        Case(check, "disconnect and new room invalidate old callbacks without touching a fresh proposal", f =>
        {
            string old = f.Offer(); NetTradeConsent.Disconnect("p2"); string next = f.Offer(); NetTradeConsent.Reset(); string fresh = f.Offer();
            return NetTradeConsent.Decide("p2", old, NetTradeConsent.Decision.Accept) != null
                && NetTradeConsent.Decide("p2", next, NetTradeConsent.Decision.Accept) != null && fresh != old && fresh != next
                && NetTradeConsent.PendingCount == 1 && NetTradeConsent.Decide("p2", fresh, NetTradeConsent.Decision.Accept) == null;
        });
        Case(check, "acceptance rechecks both balances and escort ownership", f =>
        {
            string id = f.Offer(); f.Sender.Wood = 1f; bool sender = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null;
            f.Sender.Wood = 100f; id = f.Offer(); f.Target.Ammo = 1f; bool target = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null;
            f.Target.Ammo = 100f; id = f.Offer(); NetCoop.NoteSquadOwner(9101, "p3");
            return sender && target && NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null
                && NetTrade.Count == 0 && NetTradeConsent.PendingCount == 0 && f.Sender.Wood == 100f;
        });
        Case(check, "base loss after proposal prevents acceptance", f =>
        { string id = f.Offer(); NetBases.Fallen("consent-target", 1); return NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null && NetTrade.Count == 0; });
        foreach (string owner in new[] { "p1", "p2" })
            Case(check, "in-flight disconnect cancels even after reconnection: " + owner, f =>
            { f.Accept(); NetTradeConsent.Disconnect(owner); f.AtTarget(); f.AtHome(); return f.OriginalReturned(); });
        Case(check, "delivery readiness loss cannot charge or automatically gift cargo", f =>
        { f.Accept(); f.Ready.Remove("p2"); f.AtTarget(); f.AtHome(); return f.OriginalReturned(); });
        Case(check, "target spending after consent returns sender goods", f =>
        { f.Accept(); f.Target.Ammo = 1f; f.AtTarget(); f.AtHome(); return f.Sender.Wood == 100f && f.Target.Wood == 0f && f.Target.Ammo == 1f && f.Sender.Ammo == 0f; });
        Case(check, "raid damage prevents full-price exchange and returns remaining cargo", f =>
        { f.Accept(); NetTrade.All[0].Cargo["res_wood"] = 14f; f.AtTarget(); f.AtHome(); return f.Sender.Wood == 94f && f.Target.Wood == 0f && f.Target.Ammo == 100f; });
        Case(check, "failed delivery refunds exact payment before sender goods return", f =>
        { f.Accept(); f.Target.Capacity = 0f; f.AtTarget(); f.AtHome(); return f.OriginalReturned(); });
        Case(check, "failed movement refunds sender and leaves no accepted offer", f =>
        { string id = f.Offer(); NetTrade.OrderMove = delegate { throw new InvalidOperationException("movement refused"); };
            return NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept) != null && f.Sender.Wood == 100f && NetTrade.Count == 0 && NetTradeConsent.PendingCount == 0; });
        Case(check, "refund failure persists, stops automatic retries, and authorized recall resumes", f =>
        {
            f.Accept(); f.Target.Capacity = 0f; f.Target.FailRefund = true; f.AtTarget(); for (int i = 0; i < 10; i++) f.Tick();
            var c = NetTrade.All[0]; int attempts = f.Target.RefundCalls;
            bool retained = attempts == 5 && c.RefundStopped && c.PaymentAmount == 10f && c.Cargo["res_wood"] == 20f;
            c = f.RoundTrip(); f.Tick(); bool stopped = c.RefundStopped && c.PaymentAmount == 10f && f.Target.RefundCalls == attempts;
            f.Target.FailRefund = false; bool recall = NetTrade.Cancel("p1", c.Id); f.AtHome(); return retained && stopped && recall && f.OriginalReturned();
        });
        Case(check, "a room reset inside a refund notification prevents the old convoy from issuing movement", f =>
        {
            f.Accept(); f.Target.Capacity = 0f; f.Target.FailRefund = true; f.AtTarget();
            f.Target.FailRefund = false; int moves = f.Moves;
            f.Target.OnResourceAdded += delegate { NetTrade.Reset(); }; f.Tick();
            return NetTrade.Count == 0 && f.Moves == moves;
        });
        Case(check, "legacy unauthorized outbound returns original goods without payment", f =>
        {
            var old = new NetTrade.Convoy { Id = 8, Owner = "p1", Target = "p2", Handle = 9101, CarrierId = "consent-carrier", ToX = 500f, WantResource = "res_ammo", WantAmount = 100f };
            f.Sender.Wood = 80f; old.Cargo["res_wood"] = 20f; NetTrade.Import(new List<NetTrade.Convoy> { old }); f.AtTarget(); f.AtHome(); return f.OriginalReturned();
        });
        Case(check, "save/load invalidates outbound consent and preserves original goods", f =>
        { f.Accept(); var c = f.RoundTrip(); f.AtTarget(); f.AtHome(); return !c.ConsentValid && f.OriginalReturned(); });
        Case(check, "paid return cargo survives load and blocked home capacity without duplicate deposits", f =>
        {
            f.Accept(); f.AtTarget(); var c = f.RoundTrip(); f.Sender.Capacity = 0f; f.AtHome();
            bool retained = c.Leg == 1 && c.Cargo["res_ammo"] == 10f && f.Sender.Ammo == 0f;
            f.Sender.Capacity = 1000f; f.Tick(); f.Tick(); return retained && f.Sender.Ammo == 10f && f.Target.Ammo == 90f && f.Target.Wood == 20f;
        });
        foreach (int stage in new[] { 0, 1, 2, 3 })
            Case(check, "native callback save keeps exact inventory and cargo at stage " + stage, f => f.SaveDuringNotification(stage));
        Case(check, "one-way consignments require consent without target payment", f =>
        {
            string id; string request = NetTradeConsent.Request("p1", "p2", "res_wood", 20f, "", 0f, 0, out id);
            bool waiting = f.Sender.Wood == 100f && NetTrade.Count == 0; string accepted = NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept); f.AtTarget();
            return request == null && waiting && accepted == null && f.Sender.Wood == 80f && f.Target.Wood == 20f && f.Target.Ammo == 100f;
        });
        Case(check, "snapshots are private and duplicate target proposals are bounded", f =>
        { string id = f.Offer(), other; return id != null && NetTradeConsent.Request("p1", "p2", "res_wood", 20f, "", 0f, 0, out other) != null
            && NetTradeConsent.SnapshotFor("p3").Count == 0 && NetTradeConsent.SnapshotFor("p1").Count == 1 && NetTradeConsent.SnapshotFor("p2").Count == 1; });
    }

    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> run)
    {
        bool passed = false; string detail = "";
        try { using (var fixture = new Fixture()) passed = run(fixture); } catch (Exception e) { detail = e.ToString(); }
        check("Trade consent: " + name, passed, detail);
    }
    private sealed class Fixture : IDisposable
    {
        private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly float _time = UnityEngine.Time.unscaledTime;
        internal readonly Container Sender = new Container { Wood = 100f }, Target = new Container { Ammo = 100f };
        internal readonly HashSet<string> Ready = new HashSet<string> { "p0", "p1", "p2", "p3" };
        internal readonly GroupState Carrier = new GroupState { Handle = 9101, Id = "consent-carrier", Members = 4 };
        internal int Moves; private float _tick = 100f;
        internal Fixture()
        {
            NetTradeConsent.OnChanged = null; NetCoop.ResetSaveState(); NetBases.Reset(); NetTrade.Reset(); NetPeerRegistry.Reset();
            UnityEngine.Time.unscaledTime = 100f; NetTradeConsent.Reset();
            NetPeerRegistry.Join("host"); NetPeerRegistry.Join("sender"); NetPeerRegistry.Join("target"); NetPeerRegistry.Join("other");
            NetBases.Register("consent-source", "p1", 0f, 0f, null); NetBases.Register("consent-target", "p2", 500f, 0f, null);
            NetBases.Register("consent-other", "p3", 1000f, 0f, null); NetCoop.BindSquad(9101, "p1");
            Set("_resourceIdType", typeof(ResourceID)); Set("_typesResolved", false);
            Set("_getQuantity", typeof(Container).GetMethod("GetResourceQuantity")); Set("_tryRemove", typeof(Container).GetMethod("TryRemoveResource"));
            Set("_add", typeof(Container).GetMethod("AddResource")); Set("_forceAdd", typeof(Container).GetMethod("ForceAddResource"));
            Install("p1", Sender); Install("p2", Target); NetCoop.Enter("p3");
            NetTrade.Snapshot = () => new List<GroupState> { Carrier }; NetTrade.OrderMove = delegate { Moves++; };
            NetTrade.OnEvent = null; NetTradeConsent.IsReady = owner => Ready.Contains(owner);
        }
        private void Set(string name, object value)
        { FieldInfo field = typeof(NetTreasury).GetField(name, Hidden); _fields[field] = field.GetValue(null); field.SetValue(null, value); }
        private void Install(string owner, Container container)
        {
            IDictionary purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic); object seat = Activator.CreateInstance(type, true);
            type.GetField("Native").SetValue(seat, true); type.GetField("Container").SetValue(seat, container); purses[owner] = seat;
        }
        internal string Offer()
        { string id; string error = NetTradeConsent.Request("p1", "p2", "res_wood", 20f, "res_ammo", 10f, 9101, out id); if (error != null) throw new InvalidOperationException(error); return id; }
        internal void Accept()
        { string error = NetTradeConsent.Decide("p2", Offer(), NetTradeConsent.Decision.Accept); if (error != null) throw new InvalidOperationException(error); }
        internal void Tick() { NetTrade.Tick(_tick++); }
        internal void AtTarget() { Carrier.X = 500f; Tick(); Tick(); }
        internal void AtHome() { Carrier.X = 0f; Tick(); Tick(); }
        internal bool OriginalReturned() { return Sender.Wood == 100f && Sender.Ammo == 0f && Target.Wood == 0f && Target.Ammo == 100f; }
        internal NetTrade.Convoy RoundTrip()
        { var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetTrade.Convoy>>(Newtonsoft.Json.JsonConvert.SerializeObject(NetTrade.Export())); NetTrade.Import(saved); return saved[0]; }
        internal bool SaveDuringNotification(int stage)
        {
            FrozenTrade saved = null;
            Action capture = delegate
            {
                if (saved != null) return;
                saved = Newtonsoft.Json.JsonConvert.DeserializeObject<FrozenTrade>(NetCoop.CaptureSaveSnapshot());
            };
            if (stage == 0) Sender.OnResourcesUpdated += capture;
            if (stage == 1) Target.OnResourcesUpdated += capture;
            if (stage == 2) Target.OnResourceAdded += (c, id, value, reason) => capture();
            if (stage == 3) { Target.Capacity = 0f; Target.OnResourceAdded += (c, id, value, reason) => capture(); }
            Accept(); AtTarget(); if (saved == null || saved.Convoys.Count != 1) return false;
            Sender.ClearHandlers(); Target.ClearHandlers(); Sender.Stock.Clear(); Target.Stock.Clear();
            NetTreasury.RestorePurses(saved.Purses); NetTrade.Import(saved.Convoys); AtTarget(); AtHome(); Tick();
            return stage == 2 ? Sender.Wood == 80f && Sender.Ammo == 10f && Target.Wood == 20f && Target.Ammo == 90f : OriginalReturned();
        }
        public void Dispose()
        {
            NetTradeConsent.OnChanged = null; NetTradeConsent.IsReady = null; NetCoop.ResetSaveState(); NetBases.Reset(); NetTrade.Reset(); NetPeerRegistry.Reset();
            foreach (var pair in _fields) pair.Key.SetValue(null, pair.Value); UnityEngine.Time.unscaledTime = _time;
            NetTrade.Snapshot = null; NetTrade.OrderMove = null; NetTrade.OnEvent = null;
        }
    }
    private sealed class FrozenTrade
    {
        public List<NetTrade.Convoy> Convoys;
        public Dictionary<string, Dictionary<string, float>> Purses;
    }
    internal sealed class Container
    {
        internal readonly Dictionary<ResourceID, float> Stock = new Dictionary<ResourceID, float>();
        internal float Capacity = 1000f; internal bool FailRefund; internal int RefundCalls;
        internal float Wood { get { return GetResourceQuantity(ResourceID.res_wood); } set { Stock[ResourceID.res_wood] = value; } }
        internal float Ammo { get { return GetResourceQuantity(ResourceID.res_ammo); } set { Stock[ResourceID.res_ammo] = value; } }
        public event Action<Container, ResourceID, float, ResourceAddReason> OnResourceAdded;
        public event Action OnResourcesUpdated;
        public float GetResourceQuantity(ResourceID id) { float value; return Stock.TryGetValue(id, out value) ? value : 0f; }
        public bool TryRemoveResource(ResourceID id, float amount, bool removeAllIfNeed)
        {
            float value = GetResourceQuantity(id); if (amount <= 0f || value < amount) return false; Stock[id] = value - amount;
            if (OnResourcesUpdated != null) OnResourcesUpdated(); return true;
        }
        public bool AddResource(ResourceID id, float amount, ResourceAddReason reason)
        { float total = 0f; foreach (float value in Stock.Values) total += value; if (total + amount > Capacity) return false; Deposit(id, amount, reason); return true; }
        public bool ForceAddResource(ResourceID id, float amount, ResourceAddReason reason)
        { RefundCalls++; if (FailRefund) return false; Deposit(id, amount, reason); return true; }
        private void Deposit(ResourceID id, float amount, ResourceAddReason reason)
        { Stock[id] = GetResourceQuantity(id) + amount; if (OnResourceAdded != null) OnResourceAdded(this, id, amount, reason); if (OnResourcesUpdated != null) OnResourcesUpdated(); }
        internal void ClearHandlers() { OnResourceAdded = null; OnResourcesUpdated = null; }
    }
}
