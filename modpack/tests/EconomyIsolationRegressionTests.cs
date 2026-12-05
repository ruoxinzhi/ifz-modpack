using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Gameplay.GameResources;
using IFZ.ModPack;

internal static class EconomyIsolationRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    private sealed class CappedContainer
    {
        public readonly Dictionary<ResourceID, float> Stock = new Dictionary<ResourceID, float>();
        public bool RejectForce;
        public float GetResourceQuantity(ResourceID id)
        { float value; return Stock.TryGetValue(id, out value) ? value : 0f; }
        public bool TryRemoveResource(ResourceID id, float amount, bool removeAllIfNeed)
        {
            float have = GetResourceQuantity(id);
            if (amount <= 0f || have < amount) return false;
            Stock[id] = have - amount; return true;
        }
        public bool AddResource(ResourceID id, float amount, ResourceAddReason reason) { return false; }
        public void ForceAddResource(ResourceID id, float amount, ResourceAddReason reason)
        {
            if (RejectForce) throw new InvalidOperationException("native store unavailable");
            Stock[id] = GetResourceQuantity(id) + amount;
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(GameBridge), typeof(NetTreasury) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        var existing = new Dictionary<object, object>();
        foreach (DictionaryEntry item in purses) existing[item.Key] = item.Value;
        string owner = NetCoop.CurrentOwner;
        try
        {
            purses.Clear(); NetPeerRegistry.Reset(); NetPeerRegistry.Join("host", "audit-host");
            CaptureIsolation(check, purses);
            RestoreOverflow(check, purses);
        }
        finally
        {
            purses.Clear(); foreach (var item in existing) purses[item.Key] = item.Value;
            foreach (var item in saved) item.Key.SetValue(null, item.Value);
            NetPeerRegistry.Reset(); NetCoop.Enter(owner);
        }
    }

    private static void BindContainer(Type type)
    {
        Set("_typesResolved", false); Set("_resourceIdType", typeof(ResourceID));
        Set("_getQuantity", type.GetMethod("GetResourceQuantity"));
        Set("_tryRemove", type.GetMethod("TryRemoveResource"));
        Set("_add", type.GetMethod("AddResource"));
        Set("_forceAdd", type.GetMethod("ForceAddResource"));
    }

    private static void Set(string name, object value)
    { typeof(NetTreasury).GetField(name, Hidden).SetValue(null, value); }

    private static void AddSeat(IDictionary purses, string owner, object controller, object container)
    {
        Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
        object seat = Activator.CreateInstance(type, true);
        type.GetField("Native").SetValue(seat, true);
        type.GetField("Controller").SetValue(seat, controller);
        type.GetField("Container").SetValue(seat, container);
        purses[owner] = seat;
    }

    private static void CaptureIsolation(Action<string, bool, string> check, IDictionary purses)
    {
        var host = new Controllers.StockroomsController();
        var guest = new Controllers.StockroomsController();
        BindContainer(host.Container.GetType());
        host.Container.Resources[ResourceID.res_wood] = 77f;
        guest.Container.Resources[ResourceID.res_wood] = 31f;
        AddSeat(purses, "p1", guest, guest.Container);
        GameBridge.CaptureStockrooms(host);
        LogisticsPatches.CaptureStockroomsPostfix(guest);
        check("Economy audit: guest logistics queries cannot replace the native scene stockroom",
            ReferenceEquals(GameBridge.Stockrooms(), host), "the captured scene controller must remain the host's");
        GameBridge.CaptureStockrooms(host);
        RationingPatches.CaptureStockroomsPostfix(guest);
        NetCoop.Enter("p0"); bool spent = NetTreasury.TrySpend("res_wood", 5f);
        check("Economy audit: guest ration queries cannot redirect subsequent host spending",
            spent && host.Container.GetResourceQuantity(ResourceID.res_wood) == 72f
                && guest.Container.GetResourceQuantity(ResourceID.res_wood) == 31f,
            "host=" + host.Container.GetResourceQuantity(ResourceID.res_wood)
                + " guest=" + guest.Container.GetResourceQuantity(ResourceID.res_wood));
        var nextScene = new Controllers.StockroomsController();
        GameBridge.CaptureStockrooms(nextScene);
        check("Economy audit: a new legitimate scene stockroom can replace the previous scene",
            ReferenceEquals(GameBridge.Stockrooms(), nextScene), "world changes still refresh the native controller");
    }

    private static void RestoreOverflow(Action<string, bool, string> check, IDictionary purses)
    {
        purses.Clear(); BindContainer(typeof(CappedContainer));
        var container = new CappedContainer(); AddSeat(purses, "p1", null, container);
        NetCoop.Enter("p3");
        var saved = new Dictionary<string, Dictionary<string, float>>
        {
            { "p1", new Dictionary<string, float> { { "res_wood", 150f }, { "res_grain", 17f } } }
        };
        NetTreasury.RestorePurses(Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, float>>>(
            Newtonsoft.Json.JsonConvert.SerializeObject(saved)));
        check("Economy audit: loading preserves saved resources even before warehouse capacity is restored",
            container.GetResourceQuantity(ResourceID.res_wood) == 150f
                && container.GetResourceQuantity(ResourceID.res_grain) == 17f,
            "wood=" + container.GetResourceQuantity(ResourceID.res_wood)
                + " grain=" + container.GetResourceQuantity(ResourceID.res_grain));
        check("Economy audit: purse restoration preserves the caller's identity",
            NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3", NetTreasury.CurrentOwner);
        NetCoop.Enter("p1");
        check("Economy audit: restoring overflow does not disable capacity checks for normal deposits",
            !NetTreasury.Gain("res_wood", 1f), "only exact restoration may bypass capacity");
        bool invalid = false;
        try { NetTreasury.Set("res_wood", float.NaN); }
        catch (ArgumentOutOfRangeException) { invalid = true; }
        check("Economy audit: invalid exact balances do not poison a purse",
            invalid && container.GetResourceQuantity(ResourceID.res_wood) == 150f, "non-finite balance rejected");
        container.RejectForce = true; NetCoop.Enter("p3"); bool failed = false;
        saved["p1"]["res_wood"] = 180f;
        try { NetTreasury.RestorePurses(saved); }
        catch (InvalidOperationException) { failed = true; }
        check("Economy audit: native restore failure reaches the caller and restores identity",
            failed && NetTreasury.CurrentOwner == "p3"
                && container.GetResourceQuantity(ResourceID.res_wood) == 150f,
            "a failed native deposit is never reported as a restored balance");
    }
}
