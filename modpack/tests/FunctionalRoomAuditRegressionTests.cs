using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Gameplay.GameResources;
using IFZ.ModPack;

internal static class FunctionalRoomAuditRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        bool regionsEnabled = NetRegions.Enabled;
        string owner = NetCoop.CurrentOwner;
        try
        {
            HeadquartersHistory(check);
            RegionSettlement(check);
            TransportCapacity(check);
            PurseSnapshotIntegrity(check);
            DiplomacyResults(check);
        }
        finally
        {
            NetBases.Reset(); NetRegions.Reset(); NetCoop.ResetSaveState();
            NetRegions.Enabled = regionsEnabled;
            NetCoop.Enter(owner);
        }
    }

    private static List<NetBases.SaveData> RoundTrip()
    {
        return Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetBases.SaveData>>(
            Newtonsoft.Json.JsonConvert.SerializeObject(NetBases.Export()));
    }

    private static void HeadquartersHistory(Action<string, bool, string> check)
    {
        NetBases.Reset();
        NetBases.Register("old-address", "p1", 10f, 20f, new object());
        NetBases.Register("new-address", "p1", 80f, 90f, new object());
        NetBases.Base returned = NetBases.Register("old-address", "p1", 10f, 20f, new object());
        returned.Partial = 0.5f; returned.Horizontal = true; returned.Length = 18f; returned.Rotation = 90f;
        NetBases.Import(RoundTrip());
        NetBases.Base current = NetBases.Of("p1");
        check("Room audit: returning to an earlier headquarters survives save and load",
            current != null && current.Key == "old-address" && NetBases.AliveCount == 1 && !NetBases.ShouldLose()
                && !NetBases.Find("new-address").Alive && NetBases.Count == 2,
            "alive=" + NetBases.AliveCount + " headquarters=" + (current == null ? "none" : current.Key));
        check("Room audit: headquarters history retains geometry without reviving retired records",
            current != null && current.X == 10f && current.Z == 20f && current.Partial == 0.5f
                && current.Horizontal && current.Length == 18f && current.Rotation == 90f
                && current.Structure == null && NetBases.Find("new-address").FallenDay == -1,
            "saved geometry and moved-away status must remain intact");

        NetBases.Import(new List<NetBases.SaveData>
        {
            new NetBases.SaveData { Key = "captured-old-hq", Owner = "p2", Alive = true, X = 30f, FallenDay = -1 },
            new NetBases.SaveData { Key = "retired-captor-hq", Owner = "p2", Alive = false, FallenDay = -1 },
            new NetBases.SaveData { Key = "fallen-hq", Owner = "p3", Alive = false, FallenDay = 9 },
            new NetBases.SaveData { Key = "standing-hq", Owner = "p3", Alive = true, FallenDay = -1 }
        });
        check("Room audit: captured headquarters survives an earlier position in saved history",
            NetBases.Of("p2") != null && NetBases.Of("p2").Key == "captured-old-hq"
                && !NetBases.Find("retired-captor-hq").Alive && NetBases.AliveCount == 2,
            "a later retired record cannot retire the captured standing headquarters");
        check("Room audit: fallen headquarters history still restores without a live world object",
            !NetBases.Find("fallen-hq").Alive && NetBases.Find("fallen-hq").FallenDay == 9
                && NetBases.Of("p3") != null && NetBases.Of("p3").Key == "standing-hq",
            "fallen and standing entries remain distinct");

        NetBases.Import(new List<NetBases.SaveData>
        {
            new NetBases.SaveData { Key = "legacy-first", Owner = "guest", Alive = true },
            new NetBases.SaveData { Key = "legacy-last", Owner = "guest", Alive = true },
            null, new NetBases.SaveData { Key = "invalid-owner", Owner = null, Alive = true }
        });
        check("Room audit: legacy headquarters owners retain the one-standing-base invariant",
            NetBases.Count == 2 && NetBases.AliveCount == 1 && NetBases.Of("guest").Key == "legacy-last",
            "legacy aliases and later standing records remain supported");
    }

    private static void RegionSettlement(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetBases.Reset(); NetRegions.Reset(); NetRegions.Enabled = true;
        NetBases.Register("oil-district", "p1", 0f, 0f, null);
        using (var native = new CapacityPurse())
        {
            // The origin is the oil district: five fuel for up to three rations per hour.
            native.Container.Stock[ResourceID.res_food_rations] = 10f;
            native.Container.Capacity = 0f;
            NetCoop.Enter("p3");
            NetRegions.Tick(100);
            int blocked = NetRegions.Tick(101);
            check("Room audit: full district storage never consumes upkeep without production",
                blocked == 0 && NetRegions.Grants == 0
                    && native.Container.GetResourceQuantity(ResourceID.res_fuel) == 0f
                    && native.Container.GetResourceQuantity(ResourceID.res_food_rations) == 10f,
                "produced=" + blocked + " rations=" + native.Container.GetResourceQuantity(ResourceID.res_food_rations));
            check("Room audit: blocked district settlement restores the caller colony and purse",
                NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3",
                "colony=" + NetCoop.CurrentOwner + " purse=" + NetTreasury.CurrentOwner);

            native.Container.Capacity = 1000f;
            int repeated = NetRegions.Tick(101);
            check("Room audit: releasing storage does not repay an already processed hour",
                repeated == 0 && native.Container.GetResourceQuantity(ResourceID.res_fuel) == 0f,
                "same-hour production=" + repeated);
            int produced = NetRegions.Tick(102);
            check("Room audit: a later district hour produces and consumes upkeep exactly once",
                produced == 1 && NetRegions.Grants == 1
                    && native.Container.GetResourceQuantity(ResourceID.res_fuel) == 5f
                    && native.Container.GetResourceQuantity(ResourceID.res_food_rations) == 7f,
                "produced=" + produced + " fuel=" + native.Container.GetResourceQuantity(ResourceID.res_fuel));
            check("Room audit: successful district settlement restores the caller colony and purse",
                NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3",
                "colony=" + NetCoop.CurrentOwner + " purse=" + NetTreasury.CurrentOwner);
            int rewound = NetRegions.Tick(5), resumed = NetRegions.Tick(6), duplicate = NetRegions.Tick(6);
            check("Room audit: district clock rewind reanchors and never duplicates a paid hour",
                rewound == 0 && resumed == 1 && duplicate == 0 && NetRegions.Grants == 2
                    && native.Container.GetResourceQuantity(ResourceID.res_fuel) == 10f
                    && native.Container.GetResourceQuantity(ResourceID.res_food_rations) == 4f,
                "rewound=" + rewound + " resumed=" + resumed + " duplicate=" + duplicate);
        }
    }

    private static bool Accepted(NetMessage result)
    {
        var reader = new NetReader(result.Payload); reader.U16();
        return reader.Bool();
    }

    private static void DiplomacyResults(Action<string, bool, string> check)
    {
        var fields = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetPatches).GetFields(Hidden | BindingFlags.Public))
            if (!field.IsLiteral && !field.IsInitOnly) fields[field] = field.GetValue(null);
        var broadcast = NetEvents.Broadcast; var onItem = NetEvents.OnItem;
        try
        {
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
            typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, "p0");
            NetPeerRegistry.Reset(); NetPact.Reset(); NetEvents.Reset(); NetEvents.OnItem = null;
            NetPeerRegistry.Join("host", "room-audit-host");
            NetPeerRegistry.Join("ally", "room-audit-ally");
            NetPeerRegistry.Join("other", "room-audit-other");
            NetCoop.Enter("p0");
            NetPact.TryOfferAlliance("p0", "p1"); NetPact.TryAcceptAlliance("p1", "p0");
            bool allyWar = Accepted(NetCmd.Execute(NetCmd.EncTruceSeat("p1", false, 601), new NetCmd.Env()));
            check("Room audit: a guest war command against an ally returns a truthful refusal",
                !allyWar && !NetPact.CanFight("p0", "p1") && NetEvents.Count == 0,
                "accepted=" + allyWar + " events=" + NetEvents.Count);

            NetEvents.Reset();
            NetMenus.ActionFailed = false; NetMenus.SetTruceWith("p1", false);
            check("Room audit: the host diplomacy button cannot announce a refused allied war",
                NetMenus.ActionFailed && !NetPact.CanFight("p0", "p1") && NetEvents.Count == 0
                    && NetPatches.NoticeLine().Contains("同盟"),
                "notice=" + NetPatches.NoticeLine() + " events=" + NetEvents.Count);

            NetEvents.Reset(); NetCoop.Enter("p0");
            bool war = Accepted(NetCmd.Execute(NetCmd.EncTruceSeat("p2", false, 602), new NetCmd.Env()));
            bool repeatedWar = Accepted(NetCmd.Execute(NetCmd.EncTruceSeat("p2", false, 603), new NetCmd.Env()));
            check("Room audit: authoritative war commands emit one event and repeated requests stay idempotent",
                war && repeatedWar && NetPact.CanFight("p0", "p2") && NetEvents.Count == 1
                    && NetEvents.All[0].Kind == NetEvents.WarDeclared,
                "war=" + war + " repeated=" + repeatedWar + " events=" + NetEvents.Count);
            bool peace = Accepted(NetCmd.Execute(NetCmd.EncTruceSeat("p2", true, 604), new NetCmd.Env()));
            bool repeatedPeace = Accepted(NetCmd.Execute(NetCmd.EncTruceSeat("p2", true, 605), new NetCmd.Env()));
            check("Room audit: authoritative peace commands emit one event without duplicate ceasefire notices",
                peace && repeatedPeace && !NetPact.CanFight("p0", "p2") && NetEvents.Count == 2
                    && NetEvents.All[0].Kind == NetEvents.Peace,
                "peace=" + peace + " repeated=" + repeatedPeace + " events=" + NetEvents.Count);
            NetEvents.Reset();
            NetMenus.SelectTradeTarget("p1");
            NetMenus.ActionFailed = false; NetMenus.SetTruceWith("p2", false);
            bool hostWar = !NetMenus.ActionFailed && NetPact.CanFight("p0", "p2")
                && NetEvents.Count == 1 && NetEvents.All[0].Kind == NetEvents.WarDeclared;
            NetMenus.ActionFailed = false; NetMenus.SetTruceWith("p2", true);
            check("Room audit: host war and peace use the same command path without duplicate room events",
                hostWar && !NetMenus.ActionFailed && !NetPact.CanFight("p0", "p2")
                    && NetEvents.Count == 2 && NetEvents.All[0].Kind == NetEvents.Peace,
                "host war accepted=" + hostWar + " events=" + NetEvents.Count);
            check("Room audit: diplomacy uses its confirmed player without replacing the trade recipient",
                hostWar && NetEvents.All[0].Target == "p2" && NetMenus.TradeTarget() == "p1",
                "trade recipient=" + NetMenus.TradeTarget());

            UiArtAuditRegressionTests.DiplomacyConfirmations(check);
        }
        finally
        {
            NetPatches.RemoveAll(); NetPeerRegistry.Reset(); NetPact.Reset(); NetEvents.Reset();
            foreach (var pair in fields) pair.Key.SetValue(null, pair.Value);
            NetEvents.Broadcast = broadcast; NetEvents.OnItem = onItem;
        }
    }

    private sealed class TransportVehicle : UnityEngine.Object
    {
        public object Owner { get; set; }
        public UnityEngine.Vector3 Position { get; set; }
    }

    private sealed class TransportVehicles
    {
        public readonly List<TransportVehicle> Vehicles = new List<TransportVehicle>();
    }

    private static void TransportCapacity(Action<string, bool, string> check)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden);
        object oldAssemblyCount = assemblyCount.GetValue(null);
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        var snapshot = NetTrade.Snapshot; var move = NetTrade.OrderMove; var report = NetTrade.OnEvent;
        var ready = NetTradeConsent.IsReady; var changed = NetTradeConsent.OnChanged; NetTradeConsent.OnChanged = null;
        var vehicles = new TransportVehicles();
        var scene = new Zenject.SceneContext();
        scene.Container.Values[typeof(TransportVehicles)] = vehicles;
        try
        {
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache(); NetTrade.Reset(); NetBases.Reset(); NetCoop.ResetSaveState();
            NetPeerRegistry.Join("transport-host"); NetPeerRegistry.Join("transport-sender"); NetPeerRegistry.Join("transport-target");
            NetTradeConsent.IsReady = owner => true;
            NetBases.Register("transport-home", "p1", 0f, 0f, null);
            NetBases.Register("transport-destination", "p2", 1000f, 0f, null);
            NetCoop.BindSquad(917, "p1");
            NetTrade.Snapshot = () => new List<GroupState>
            { new GroupState { Handle = 917, Id = "transport-carrier", Members = 4, X = 0f, Z = 0f } };
            int orders = 0; NetTrade.OrderMove = (handle, x, z) => orders++; NetTrade.OnEvent = null;
            // Cold room initialization can load assemblies and invalidate ReflectionUtil's cache.
            types["Controllers.VehiclesController"] = typeof(TransportVehicles);
            types["Gameplay.Vehicles.Vehicle"] = typeof(TransportVehicle);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            int near = NetTrade.VehiclesNear(0f, 0f, 150f);
            float capacity = NetTrade.CapacityFor("p1");
            check("Transport capacity: a resolved empty garage uses the foot limit",
                near == 0 && capacity == 150f,
                "controller=" + ReferenceEquals(GameBridge.Resolve("Controllers.VehiclesController"), vehicles)
                    + " vehicles=" + near + " capacity=" + capacity);
            using (var purse = new CapacityPurse())
            {
                purse.Container.Capacity = 10000f;
                purse.Container.Stock[ResourceID.res_food_rations] = 1000f;
                NetTreasury.Enter("p2"); NetTreasury.Set("res_ammo", 1000f); NetTreasury.Enter(NetCoop.CurrentOwner);
                string refused = AcceptedTransport(151f, "", 0f);
                check("Transport capacity: overweight outbound cargo is refused before charging or moving",
                    !string.IsNullOrEmpty(refused) && orders == 0 && NetTrade.Count == 0
                        && purse.Container.GetResourceQuantity(ResourceID.res_food_rations) == 1000f,
                    "refusal=" + (refused ?? "none") + " orders=" + orders);
                NetTrade.Reset(); orders = 0; purse.Container.Stock[ResourceID.res_food_rations] = 1000f;
                refused = AcceptedTransport(10f, "res_ammo", 151f);
                check("Transport capacity: overweight return cargo is refused before charging or moving",
                    !string.IsNullOrEmpty(refused) && orders == 0 && NetTrade.Count == 0
                        && purse.Container.GetResourceQuantity(ResourceID.res_food_rations) == 1000f,
                    "the same walking squad cannot bring back more than it can carry");
                NetTrade.Reset(); orders = 0; purse.Container.Stock[ResourceID.res_food_rations] = 1000f;
                string accepted = AcceptedTransport(150f, "res_ammo", 150f);
                check("Transport capacity: the exact foot limit dispatches once with one debit",
                    accepted == null && orders == 1 && NetTrade.Count == 1
                        && purse.Container.GetResourceQuantity(ResourceID.res_food_rations) == 850f,
                    "refusal=" + (accepted ?? "none"));
                NetTrade.Reset(); orders = 0; purse.Container.Stock[ResourceID.res_food_rations] = 1000f;
                vehicles.Vehicles.Add(new TransportVehicle { Owner = null, Position = new UnityEngine.Vector3(0f, 0f, 0f) });
                vehicles.Vehicles.Add(new TransportVehicle { Owner = new object(), Position = new UnityEngine.Vector3(151f, 0f, 0f) });
                check("Transport capacity: abandoned and distant vehicles do not grant a truck load",
                    NetTrade.VehiclesNear(0f, 0f, 150f) == 0 && NetTrade.CapacityFor("p1") == 150f,
                    "native Vector3 coordinates are fields");
                object foreignVehicleOwner = new object();
                NetCoop.BindSquad(NetHost.HandleOf(foreignVehicleOwner), "p2");
                vehicles.Vehicles.Add(new TransportVehicle { Owner = foreignVehicleOwner, Position = new UnityEngine.Vector3(150f, 0f, 0f) });
                check("Transport capacity: another player's vehicle does not grant this player a truck load",
                    NetTrade.VehiclesNear(0f, 0f, 150f) == 1 && NetTrade.CapacityFor("p1") == 150f,
                    "near=" + NetTrade.VehiclesNear(0f, 0f, 150f)
                        + " capacity=" + NetTrade.CapacityFor("p1"));
                vehicles.Vehicles.RemoveAt(vehicles.Vehicles.Count - 1);
                object ownVehicleOwner = new object();
                NetCoop.BindSquad(NetHost.HandleOf(ownVehicleOwner), "p1");
                vehicles.Vehicles.Add(new TransportVehicle { Owner = ownVehicleOwner, Position = new UnityEngine.Vector3(150f, 0f, 0f) });
                string pending;
                string proposal = NetTradeConsent.Request("p1", "p2", "res_food_rations", 500f, "res_ammo", 500f, 0, out pending);
                vehicles.Vehicles.RemoveAt(vehicles.Vehicles.Count - 1);
                string changedCapacity = NetTradeConsent.Decide("p2", pending, NetTradeConsent.Decision.Accept);
                check("Transport capacity: losing the available truck after proposal prevents acceptance and debit",
                    proposal == null && changedCapacity != null && orders == 0 && NetTrade.Count == 0
                        && purse.Container.GetResourceQuantity(ResourceID.res_food_rations) == 1000f, "refusal=" + changedCapacity);
                object replacementVehicleOwner = new object();
                NetCoop.BindSquad(NetHost.HandleOf(replacementVehicleOwner), "p1");
                vehicles.Vehicles.Add(new TransportVehicle { Owner = replacementVehicleOwner, Position = new UnityEngine.Vector3(150f, 0f, 0f) });
                accepted = AcceptedTransport(500f, "res_ammo", 500f);
                check("Transport capacity: a vehicle at the garage boundary enables both truck legs",
                    NetTrade.VehiclesNear(0f, 0f, 150f) == 1 && NetTrade.CapacityFor("p1") == 500f
                        && accepted == null && orders == 1 && NetTrade.Count == 1
                        && purse.Container.GetResourceQuantity(ResourceID.res_food_rations) == 500f,
                    "refusal=" + (accepted ?? "none"));
            }
            UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext)); GameBridge.ClearResolveCache();
            check("Transport capacity: an unavailable garage retains the existing compatibility fallback",
                NetTrade.VehiclesNear(0f, 0f, 150f) == -1 && NetTrade.CapacityFor("p1") == 500f,
                "unknown data remains distinct from a known empty garage");
        }
        finally
        {
            NetTrade.Reset(); NetTrade.Snapshot = snapshot; NetTrade.OrderMove = move; NetTrade.OnEvent = report;
            NetTradeConsent.IsReady = ready; NetTradeConsent.OnChanged = changed;
            types.Clear(); foreach (var pair in oldTypes) types[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, oldAssemblyCount);
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache(); NetBases.Reset(); NetCoop.ResetSaveState();
        }
    }

    private static string AcceptedTransport(float amount, string want, float wanted)
    {
        string id; string error = NetTradeConsent.Request("p1", "p2", "res_food_rations", amount, want, wanted, 0, out id);
        return error ?? NetTradeConsent.Decide("p2", id, NetTradeConsent.Decision.Accept);
    }

    private static void PurseSnapshotIntegrity(Action<string, bool, string> check)
    {
        using (var purse = new CapacityPurse())
        {
            purse.SeedLedger("res_cans", 37f);
            purse.Container.Stock[ResourceID.res_cans] = 0f;
            purse.Container.Stock[ResourceID.res_ammo] = 12f;
            NetCoop.Enter("p3");
            Dictionary<string, Dictionary<string, float>> captured = NetTreasury.CapturePurses();
            float cans;
            check("Purse snapshot: an exhausted native resource cannot revive its pre-binding ledger balance",
                (!captured["p1"].TryGetValue("res_cans", out cans) || cans == 0f)
                    && captured["p1"]["res_ammo"] == 12f,
                "saved cans=" + (captured["p1"].TryGetValue("res_cans", out cans) ? cans.ToString() : "absent"));
            purse.Container.FailReads = true;
            bool rejected = false;
            try { NetTreasury.CapturePurses(); }
            catch (Exception) { rejected = true; }
            check("Purse snapshot: native read failure refuses the snapshot instead of serializing invented zero balances",
                rejected, "a failed read is not an authoritative empty warehouse");
            purse.Container.FailReads = false;
            purse.Container.Stock[ResourceID.res_cans] = -1f;
            NetTreasury.Enter("p1");
            bool durableSaved = false;
            float savedCans = -1f, savedAmmo = -1f;
            string durableFailure = null;
            try
            {
                Dictionary<string, Dictionary<string, float>> durable = NetTreasury.CapturePurses();
                durableSaved = durable["p1"].TryGetValue("res_cans", out savedCans)
                    && durable["p1"].TryGetValue("res_ammo", out savedAmmo);
            }
            catch (Exception error)
            {
                durableFailure = error.GetType().Name + ": " + error.Message;
            }
            check("Purse snapshot: an invalid native reading cannot block a durable room save",
                durableSaved && savedCans == 0f && savedAmmo == 12f,
                durableFailure ?? ("cans=" + savedCans + " ammo=" + savedAmmo));
            Dictionary<string, float> live = NetTreasury.SnapshotResourcesForNetwork();
            NetTreasury.Enter("p3");
            check("Purse snapshot: an invalid native resource cannot block live room heartbeats",
                live != null && !live.ContainsKey("res_cans") && live["res_ammo"] == 12f,
                "omit the untrusted balance and keep the valid readings");
            check("Purse snapshot: both success and failure restore the caller's purse context",
                NetTreasury.CurrentOwner == "p3" && NetCoop.CurrentOwner == "p3",
                "purse=" + NetTreasury.CurrentOwner + " colony=" + NetCoop.CurrentOwner);
        }
    }

    internal sealed class LimitedContainer
    {
        public readonly Dictionary<ResourceID, float> Stock = new Dictionary<ResourceID, float>();
        public float Capacity;
        public bool FailReads;
        public float GetResourceQuantity(ResourceID id)
        {
            if (FailReads) throw new InvalidOperationException("native warehouse read failure");
            float value; return Stock.TryGetValue(id, out value) ? value : 0f;
        }
        public bool TryRemoveResource(ResourceID id, float amount, bool removeAllIfNeed)
        {
            float have = GetResourceQuantity(id);
            if (amount <= 0f || amount > have) return false;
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

    internal sealed class CapacityPurse : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly IDictionary _purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        private readonly Dictionary<object, object> _savedPurses = new Dictionary<object, object>();
        public readonly LimitedContainer Container = new LimitedContainer();
        public CapacityPurse()
        {
            foreach (DictionaryEntry entry in _purses) _savedPurses[entry.Key] = entry.Value;
            _purses.Clear();
            Set("_resourceIdType", typeof(ResourceID)); Set("_typesResolved", false);
            Set("_getQuantity", typeof(LimitedContainer).GetMethod("GetResourceQuantity"));
            Set("_tryRemove", typeof(LimitedContainer).GetMethod("TryRemoveResource"));
            Set("_add", typeof(LimitedContainer).GetMethod("AddResource"));
            Set("_forceAdd", typeof(LimitedContainer).GetMethod("ForceAddResource"));
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(type, true);
            type.GetField("Native").SetValue(seat, true); type.GetField("Container").SetValue(seat, Container);
            _purses["p1"] = seat;
        }
        private void Set(string name, object value)
        {
            FieldInfo field = typeof(NetTreasury).GetField(name, Hidden);
            _fields[field] = field.GetValue(null); field.SetValue(null, value);
        }
        public void SeedLedger(string resource, float amount)
        {
            object seat = _purses["p1"];
            var ledger = (Dictionary<string, float>)seat.GetType().GetField("Ledger").GetValue(seat);
            ledger[resource] = amount;
        }
        public void Dispose()
        {
            _purses.Clear(); foreach (var pair in _savedPurses) _purses[pair.Key] = pair.Value;
            foreach (var pair in _fields) pair.Key.SetValue(null, pair.Value);
        }
    }
}
