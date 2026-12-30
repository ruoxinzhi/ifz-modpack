using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Gameplay.GameResources;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class PrivatePurseSnapshotRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    private sealed class Stockrooms
    {
        public Resources Container { get; private set; }
        public Resources VirtualResourcesContainer { get; private set; }
    }

    private sealed class Resources
    {
        public static int FoodShelfLife = 3;
        public static int MeatShelfLife = 3;
        public static int CorpseDecayDays = 3;
        public static int TotalMutations;
        public int FreeCrates = 1000;
        public bool CapacityUnavailable;
        public event Action OnResourcesUpdated;
        private readonly Dictionary<ResourceID, float> _resources = new Dictionary<ResourceID, float>();
        private readonly float[] _food = new float[FoodShelfLife];
        private readonly float[] _meat = new float[MeatShelfLife];
        private readonly float[] _corpses = new float[CorpseDecayDays];
        private readonly Dictionary<ResourceID, float> _produced24 = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _scavenged24 = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _used24 = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _producedPrevious = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _scavengedPrevious = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _usedPrevious = new Dictionary<ResourceID, float>();
        public IReadOnlyDictionary<ResourceID, float> ResourcesProducedInLast24H { get { return _produced24; } }
        public IReadOnlyDictionary<ResourceID, float> ResourcesScavengedInLast24H { get { return _scavenged24; } }
        public IReadOnlyDictionary<ResourceID, float> ResourcesUsedInLast24H { get { return _used24; } }
        public IReadOnlyDictionary<ResourceID, float> ResourcesProducedPreviousDay { get { return _producedPrevious; } }
        public IReadOnlyDictionary<ResourceID, float> ResourcesScavengedPreviousDay { get { return _scavengedPrevious; } }
        public IReadOnlyDictionary<ResourceID, float> ResourcesUsedPreviousDay { get { return _usedPrevious; } }

        public float GetResourceQuantity(ResourceID id)
        { float value; return _resources.TryGetValue(id, out value) ? value : 0f; }
        public bool TryRemoveResource(ResourceID id, float amount, bool removeAll)
        {
            float current = GetResourceQuantity(id);
            bool removed = current >= amount || removeAll;
            if (removed)
            {
                TotalMutations++;
                _resources[id] = Math.Max(0f, current - amount);
                OnResourcesUpdated?.Invoke();
            }
            if (ZenjectExtensions.Installers.GameInitializer.IsGameStarted)
            {
                float used;
                _used24.TryGetValue(id, out used);
                _used24[id] = used + amount;
            }
            float remainingAge = amount;
            float[] age = PerishableBuckets(id);
            for (int i = 0; age != null && i < age.Length && remainingAge > 0f; i++)
            {
                float take = Math.Min(age[i], remainingAge);
                age[i] -= take; remainingAge -= take;
            }
            return removed;
        }
        public bool HasEnoughSpace(ResourceID id, float amount)
        {
            if (CapacityUnavailable) throw new InvalidOperationException("capacity unavailable");
            float value = GetResourceQuantity(id);
            return FreeCrates + ((float)Math.Ceiling(value) - value) >= amount;
        }
        public bool AddResource(ResourceID id, float amount, ResourceAddReason reason)
        {
            if (!HasEnoughSpace(id, amount)) return false;
            ForceAddResource(id, amount, reason); return true;
        }
        public void ForceAddResource(ResourceID id, float amount, ResourceAddReason reason)
        {
            TotalMutations++;
            _resources[id] = GetResourceQuantity(id) + amount;
            OnResourcesUpdated?.Invoke();
            float[] age = PerishableBuckets(id);
            if (age != null) age[age.Length - 1] += amount;
        }
        public List<float> GetFoodRationsExpirations() { return new List<float>(_food); }
        public List<float> GetMeatRationsExpirations() { return new List<float>(_meat); }
        public List<float> GetCorpsesRationsExpirations() { return new List<float>(_corpses); }
        public void LoadResourceExpirations(ResourceID id, List<float> values)
        {
            TotalMutations++;
            float[] target = PerishableBuckets(id);
            if (target == null) return;
            if (values == null || values.Count == 0 || values.Count != target.Length)
            { target[target.Length - 1] = GetResourceQuantity(id); return; }
            values.CopyTo(target);
        }
        public void AddResourceStat(IReadOnlyDictionary<ResourceID, float> target, ResourceID id, float amount)
        {
            var values = (Dictionary<ResourceID, float>)target;
            if (!values.ContainsKey(id)) values.Add(id, amount);
        }
        public void Seed(ResourceID id, float value) { _resources[id] = value; }
        public float[] Buckets(ResourceID id)
        { return PerishableBuckets(id); }
        private float[] PerishableBuckets(ResourceID id)
        { return id == ResourceID.res_food_rations ? _food : id == ResourceID.res_meat ? _meat
            : id == ResourceID.virt_corpse ? _corpses : null; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetTreasury).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        IDictionary purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        var priorPurses = new Dictionary<object, object>();
        foreach (DictionaryEntry entry in purses) priorPurses[entry.Key] = entry.Value;
        string owner = NetCoop.CurrentOwner;
        bool gameStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        try
        {
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            purses.Clear();
            Set("_typesResolved", true);
            Set("_stockroomsType", typeof(Stockrooms));
            Set("_containerType", typeof(Resources));
            Set("_resourceIdType", typeof(ResourceID));
            Set("_getQuantity", typeof(Resources).GetMethod("GetResourceQuantity"));
            Set("_tryRemove", typeof(Resources).GetMethod("TryRemoveResource"));
            Set("_add", typeof(Resources).GetMethod("AddResource"));
            Set("_forceAdd", typeof(Resources).GetMethod("ForceAddResource"));
            Set("_hasEnoughSpace", typeof(Resources).GetMethod("HasEnoughSpace"));
            Set("_canStore", null);

            NetCoop.ResetSaveState();
            NetCoop.Arm();
            NetCoop.Enter("p1");
            var stockrooms = (Stockrooms)NetTreasury.Purse;
            var physical = (Resources)stockrooms.Container;
            var virtualResources = (Resources)stockrooms.VirtualResourcesContainer;
            physical.Seed(ResourceID.res_food_rations, 40f);
            physical.Buckets(ResourceID.res_food_rations)[0] = 7f;
            physical.Buckets(ResourceID.res_food_rations)[1] = 13f;
            physical.Buckets(ResourceID.res_food_rations)[2] = 20f;
            physical.Seed(ResourceID.res_meat, 15f);
            physical.Buckets(ResourceID.res_meat)[0] = 3f;
            physical.Buckets(ResourceID.res_meat)[1] = 5f;
            physical.Buckets(ResourceID.res_meat)[2] = 7f;
            virtualResources.Seed(ResourceID.virt_corpse, 6f);
            virtualResources.Buckets(ResourceID.virt_corpse)[0] = 2f;
            virtualResources.Buckets(ResourceID.virt_corpse)[2] = 4f;
            physical.AddResourceStat(physical.ResourcesProducedInLast24H, ResourceID.res_food_rations, 17f);
            NetCoop.Enter("p1");
            bool insufficientSpend = !NetTreasury.TrySpend("res_food_rations", 50f);
            NetCoop.Exit();

            physical.Seed(ResourceID.res_cans, -1f);
            virtualResources.Seed(ResourceID.res_ammo, float.PositiveInfinity);
            string failure = null;
            JObject normalized = null;
            try { normalized = JObject.Parse(NetCoop.CaptureSaveSnapshot()); }
            catch (InvalidDataException error) { failure = error.Message; }
            check("Private purse snapshot: a complete room save normalizes invalid native readings in both stores",
                normalized != null && (float)normalized["Purses"]["p1"]["res_cans"] == 0f
                    && (float)normalized["PurseStates"]["p1"]["Resources"]["res_cans"] == 0f
                    && (float)normalized["PurseStates"]["p1"]["VirtualResources"]["res_ammo"] == 0f
                    && (float)normalized["PurseStates"]["p1"]["Resources"]["res_food_rations"] == 40f
                    && (float)normalized["PurseStates"]["p1"]["VirtualResources"]["virt_corpse"] == 6f
                    && physical.GetResourceQuantity(ResourceID.res_cans) == -1f,
                failure ?? "the legacy and detailed snapshots must agree without modifying live resources");
            physical.Seed(ResourceID.res_cans, 0f);
            virtualResources.Seed(ResourceID.res_ammo, 0f);

            physical.Seed(ResourceID.res_meat, -1f);
            bool rejected = false;
            try { NetCoop.CaptureSaveSnapshot(); }
            catch (InvalidDataException) { rejected = true; }
            check("Private purse snapshot: normalizing a balance cannot discard conflicting perishable batches",
                rejected, "nonempty expiration buckets disagree with an empty stock");
            Array.Clear(physical.Buckets(ResourceID.res_meat), 0, 3);
            normalized = null;
            try { normalized = JObject.Parse(NetCoop.CaptureSaveSnapshot()); }
            catch (InvalidDataException error) { failure = error.Message; }
            check("Private purse snapshot: empty age buckets permit a normalized perishable balance",
                normalized != null && (float)normalized["PurseStates"]["p1"]["Resources"]["res_meat"] == 0f,
                failure ?? "compare shelf data to the frozen balance, not a second untrusted read");
            physical.Seed(ResourceID.res_meat, 15f);
            physical.LoadResourceExpirations(ResourceID.res_meat, new List<float> { 3f, 5f, 7f });

            string snapshot = NetCoop.CaptureSaveSnapshot();
            JObject paper = JObject.Parse(snapshot);
            JObject purseStates = paper["PurseStates"] as JObject;
            JObject state = purseStates == null ? null : purseStates["p1"] as JObject;
            bool containsBothStores = state != null
                && (float)state["Resources"]["res_food_rations"] == 40f
                && (float)state["VirtualResources"]["virt_corpse"] == 6f;
            bool containsAges = state != null && state["PhysicalExpirations"] != null
                && state["VirtualExpirations"] != null
                && (float)state["PhysicalExpirations"]["res_food_rations"][0] == 7f
                && (float)state["VirtualExpirations"]["virt_corpse"][0] == 2f;

            string directory = Path.Combine(Path.GetTempPath(), "ifz-purse-snapshot-" + Guid.NewGuid().ToString("N"));
            try
            {
                NetCoop.WriteSaveSnapshot(directory, snapshot, null);
                NetCoop.ResetSaveState();
                NetCoop.Load(directory);
                NetCoop.Enter("p1");
                var restoredController = (Stockrooms)NetTreasury.Purse;
                var restoredPhysical = restoredController.Container;
                var restoredVirtual = restoredController.VirtualResourcesContainer;
                check("Private purse snapshot: physical and virtual balances are captured separately",
                    containsBothStores && restoredPhysical.GetResourceQuantity(ResourceID.res_food_rations) == 40f
                        && restoredVirtual.GetResourceQuantity(ResourceID.virt_corpse) == 6f,
                    "virtual inventory must not disappear into the legacy physical-only map");
                check("Private purse snapshot: resource age buckets survive save and load",
                    insufficientSpend && containsAges
                        && restoredPhysical.Buckets(ResourceID.res_food_rations)[0] == 7f
                        && restoredVirtual.Buckets(ResourceID.virt_corpse)[0] == 2f,
                    "physical food and virtual corpse expiration order must be restored");
                check("Private purse snapshot: native production statistics survive restoration without invented usage",
                    restoredPhysical.ResourcesProducedInLast24H[ResourceID.res_food_rations] == 17f
                        && restoredPhysical.ResourcesUsedInLast24H.Count == 0,
                    "container replacement must not record float.MaxValue consumption");

                var legacy = JObject.Parse(snapshot);
                legacy.Remove("PurseStates");
                NetCoop.WriteSaveSnapshot(directory, legacy.ToString(), null);
                NetCoop.Load(directory); NetCoop.Enter("p1");
                check("Private purse snapshot: historical flat purse saves retain their physical balances",
                    NetTreasury.Get("res_food_rations") == 40f, "absent new state selects the supported legacy migration");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

            RejectMalformedSnapshots(check, snapshot);
            RestoreChangedShelfLife(check, snapshot);
            CheckTransferCapacity(check);
        }
        finally
        {
            Resources.FoodShelfLife = Resources.MeatShelfLife = Resources.CorpseDecayDays = 3;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = gameStarted;
            NetCoop.ResetSaveState();
            purses.Clear(); foreach (var entry in priorPurses) purses[entry.Key] = entry.Value;
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            NetCoop.Enter(owner);
        }
    }

    private static void Set(string name, object value)
    { typeof(NetTreasury).GetField(name, Hidden).SetValue(null, value); }

    private static void CheckTransferCapacity(Action<string, bool, string> check)
    {
        const ResourceID food = ResourceID.res_food_rations;
        NetCoop.Enter("p1");
        var sender = ((Stockrooms)NetTreasury.Purse).Container;
        sender.Seed(food, 100f);
        sender.LoadResourceExpirations(food, new List<float> { 100f, 0f, 0f });
        NetCoop.Enter("p2");
        var receiver = ((Stockrooms)NetTreasury.Purse).Container;
        receiver.Seed(food, 0.5f);
        receiver.LoadResourceExpirations(food, new List<float> { 0f, 0f, 0.5f });
        receiver.FreeCrates = 0;
        int changes = 0;
        sender.OnResourcesUpdated += delegate { changes++; };
        receiver.OnResourcesUpdated += delegate { changes++; };

        var loot = NetCoop.Transfer("p1", "p2", 0.03f, 200f);
        check("Private purse transfer: a full raider cannot refresh expiring rations or create usage and events",
            loot.Count == 0 && changes == 0 && sender.ResourcesUsedInLast24H.Count == 0
                && sender.GetResourceQuantity(food) == 100f && receiver.GetResourceQuantity(food) == 0.5f
                && EqualBuckets(new[] { 100f, 0f, 0f }, sender.Buckets(food)),
            "expiring=" + sender.Buckets(food)[0] + " fresh=" + sender.Buckets(food)[2] + " events=" + changes);

        int before = changes;
        receiver.CapacityUnavailable = true;
        bool refused = !NetCoop.MoveExact("p1", "p2", "res_food_rations", 1f);
        receiver.CapacityUnavailable = false;
        check("Private purse transfer: a failed capacity read leaves the sender and caller untouched",
            refused && changes == before && NetTreasury.CurrentOwner == "p2" && NetCoop.CurrentOwner == "p2",
            "events=" + (changes - before) + " current=" + NetTreasury.CurrentOwner);

        before = changes;
        bool moved = NetCoop.MoveExact("p1", "p2", "res_food_rations", 0.5f);
        check("Private purse transfer: a half-filled crate can take an exact half even at zero free crates",
            moved && changes == before + 2 && sender.GetResourceQuantity(food) == 99.5f
                && receiver.GetResourceQuantity(food) == 1f && sender.Buckets(food)[0] == 99.5f
                && receiver.Buckets(food)[2] == 1f && sender.ResourcesUsedInLast24H[food] == 0.5f,
            "expiring=" + sender.Buckets(food)[0] + " received=" + receiver.GetResourceQuantity(food));
    }

    private static void RejectMalformedSnapshots(Action<string, bool, string> check, string snapshot)
    {
        RejectWithoutMutation(check, snapshot, "unknown statistics target", delegate(NetTreasury.PurseSnapshot state)
        { state.PhysicalStats["UnknownStats"] = new Dictionary<string, float>(); });
        RejectWithoutMutation(check, snapshot, "missing statistics group", delegate(NetTreasury.PurseSnapshot state)
        { state.PhysicalStats.Remove("ResourcesUsedInLast24H"); });
        RejectWithoutMutation(check, snapshot, "rich data marked as ledger-only", delegate(NetTreasury.PurseSnapshot state)
        { state.Native = false; });
        RejectWithoutMutation(check, snapshot, "expiration balance mismatch", delegate(NetTreasury.PurseSnapshot state)
        { state.PhysicalExpirations["res_food_rations"][0] += 1f; });
        RejectWithoutMutation(check, snapshot, "undefined numeric resource", delegate(NetTreasury.PurseSnapshot state)
        { state.Resources["999"] = 1f; });
        RejectWithoutMutation(check, snapshot, "duplicate canonical resource", delegate(NetTreasury.PurseSnapshot state)
        { state.Resources["res_medicines"] = 1f; });
        RejectWithoutMutation(check, snapshot, "empty expiration buckets", delegate(NetTreasury.PurseSnapshot state)
        { state.PhysicalExpirations["res_meat"].Clear(); });
        RejectWithoutMutation(check, snapshot, "unknown expiration resource", delegate(NetTreasury.PurseSnapshot state)
        { state.PhysicalExpirations["res_wood"] = new List<float>(); });
    }

    private static void RestoreChangedShelfLife(Action<string, bool, string> check, string snapshot)
    {
        try
        {
            RestoreWithShelfLife(check, snapshot, "shorter food shelf life", 2, 3, 3,
                new[] { 7f, 33f }, new[] { 3f, 5f, 7f }, new[] { 2f, 0f, 4f }, true);
            RestoreWithShelfLife(check, snapshot, "longer food shelf life", 5, 3, 3,
                new[] { 7f, 13f, 20f, 0f, 0f }, new[] { 3f, 5f, 7f }, new[] { 2f, 0f, 4f }, true);
            RestoreWithShelfLife(check, snapshot, "shorter meat shelf life", 3, 2, 3,
                new[] { 7f, 13f, 20f }, new[] { 3f, 12f }, new[] { 2f, 0f, 4f }, true);
            RestoreWithShelfLife(check, snapshot, "longer meat shelf life", 3, 5, 3,
                new[] { 7f, 13f, 20f }, new[] { 3f, 5f, 7f, 0f, 0f }, new[] { 2f, 0f, 4f }, true);
            RestoreWithShelfLife(check, snapshot, "shorter corpse decay time", 3, 3, 2,
                new[] { 7f, 13f, 20f }, new[] { 3f, 5f, 7f }, new[] { 2f, 4f }, true);
            RestoreWithShelfLife(check, snapshot, "longer corpse decay time", 3, 3, 5,
                new[] { 7f, 13f, 20f }, new[] { 3f, 5f, 7f }, new[] { 2f, 0f, 4f, 0f, 0f }, true);
            RestoreWithShelfLife(check, snapshot, "changed shelf life for a newly restored seat", 5, 2, 5,
                new[] { 7f, 13f, 20f, 0f, 0f }, new[] { 3f, 12f }, new[] { 2f, 0f, 4f, 0f, 0f }, false);
        }
        finally
        {
            NetCoop.ResetSaveState();
            Resources.FoodShelfLife = Resources.MeatShelfLife = Resources.CorpseDecayDays = 3;
        }
    }

    private static void RestoreWithShelfLife(Action<string, bool, string> check, string snapshot,
        string reason, int foodLife, int meatLife, int corpseLife, float[] food, float[] meat, float[] corpses,
        bool existingSeat)
    {
        NetCoop.ResetSaveState();
        Resources.FoodShelfLife = foodLife; Resources.MeatShelfLife = meatLife; Resources.CorpseDecayDays = corpseLife;
        NetCoop.Enter("p1");
        if (existingSeat) { object controller = NetTreasury.Purse; }
        bool restored = false;
        string error = "restored";
        try { NetTreasury.RestorePurseStates(States(snapshot)); restored = true; }
        catch (InvalidDataException e) { error = e.Message; }
        Stockrooms loaded = restored ? (Stockrooms)NetTreasury.Purse : null;
        check("Private purse snapshot: " + reason + " preserves bounded remaining lifetime",
            loaded != null && loaded.Container.GetResourceQuantity(ResourceID.res_food_rations) == 40f
                && loaded.Container.GetResourceQuantity(ResourceID.res_meat) == 15f
                && loaded.VirtualResourcesContainer.GetResourceQuantity(ResourceID.virt_corpse) == 6f
                && EqualBuckets(food, loaded.Container.Buckets(ResourceID.res_food_rations))
                && EqualBuckets(meat, loaded.Container.Buckets(ResourceID.res_meat))
                && EqualBuckets(corpses, loaded.VirtualResourcesContainer.Buckets(ResourceID.virt_corpse))
                && loaded.Container.ResourcesProducedInLast24H[ResourceID.res_food_rations] == 17f
                && loaded.Container.ResourcesUsedInLast24H.Count == 0,
            error + "; earlier expiration buckets stay ordered, surplus goes to the new last bucket");
    }

    private static void RejectWithoutMutation(Action<string, bool, string> check, string snapshot,
        string reason, Action<NetTreasury.PurseSnapshot> corrupt)
    {
        NetCoop.ResetSaveState(); NetCoop.Enter("p1");
        var controller = (Stockrooms)NetTreasury.Purse;
        Resources physical = controller.Container, virtualResources = controller.VirtualResourcesContainer;
        physical.Seed(ResourceID.res_food_rations, 11f);
        Array.Clear(physical.Buckets(ResourceID.res_food_rations), 0, Resources.FoodShelfLife);
        physical.Buckets(ResourceID.res_food_rations)[0] = 4f;
        physical.Buckets(ResourceID.res_food_rations)[Resources.FoodShelfLife - 1] = 7f;
        virtualResources.Seed(ResourceID.virt_corpse, 9f);
        virtualResources.Buckets(ResourceID.virt_corpse)[0] = 2f;
        virtualResources.Buckets(ResourceID.virt_corpse)[Resources.CorpseDecayDays - 1] = 7f;
        physical.AddResourceStat(physical.ResourcesProducedInLast24H, ResourceID.res_food_rations, 5f);
        float[] food = (float[])physical.Buckets(ResourceID.res_food_rations).Clone();
        float[] corpses = (float[])virtualResources.Buckets(ResourceID.virt_corpse).Clone();
        var states = States(snapshot);
        if (corrupt != null) corrupt(states["p1"]);
        int writes = Resources.TotalMutations;
        bool rejected = false;
        string error = "accepted";
        try { NetTreasury.RestorePurseStates(states); }
        catch (InvalidDataException e) { rejected = true; error = e.Message; }
        check("Private purse snapshot: " + reason + " is rejected before mutation",
            rejected && Resources.TotalMutations == writes && NetTreasury.Owners.Contains("p1")
                && ReferenceEquals(NetTreasury.Purse, controller) && NetTreasury.CurrentOwner == "p1"
                && physical.GetResourceQuantity(ResourceID.res_food_rations) == 11f
                && virtualResources.GetResourceQuantity(ResourceID.virt_corpse) == 9f
                && EqualBuckets(food, physical.Buckets(ResourceID.res_food_rations))
                && EqualBuckets(corpses, virtualResources.Buckets(ResourceID.virt_corpse))
                && physical.ResourcesProducedInLast24H[ResourceID.res_food_rations] == 5f
                && physical.ResourcesUsedInLast24H.Count == 0,
            error + "; inventory writes=" + (Resources.TotalMutations - writes));
    }

    private static Dictionary<string, NetTreasury.PurseSnapshot> States(string snapshot)
    { return JObject.Parse(snapshot)["PurseStates"].ToObject<Dictionary<string, NetTreasury.PurseSnapshot>>(); }

    private static bool EqualBuckets(float[] expected, float[] actual)
    {
        if (expected.Length != actual.Length) return false;
        for (int i = 0; i < expected.Length; i++) if (expected[i] != actual[i]) return false;
        return true;
    }
}
