using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FunctionalNativeAuditRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private sealed class Keys { public bool IsShifPressed { get; set; } }
    private sealed class Handler
    {
        public int Calls;
        public object Order;
        public string Owner;
        public bool ClearOrders;
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = true)
        { Calls++; Order = order; Owner = NetCoop.CurrentOwner; ClearOrders = clearOrders; }
    }
    private sealed class Group
    {
        public Handler OrdersHandlers { get; } = new Handler();
    }
    private sealed class Controller
    {
        public readonly List<object> Selected = new List<object>();
        public readonly List<object> All = new List<object>();
        public IEnumerable<object> Squads { get { return All; } }
        public readonly Keys _gameKeysController = new Keys();
        public void MoveToHqAllSquads() { }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetOrders) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        string current = NetCoop.CurrentOwner;
        try
        {
            NetCoop.ResetSaveState(); NetBases.Reset(); NetGroups.Reset();
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            Set("_hosting", false); Set("_session", null); Set("_guestReadySent", false);
            Set("_guestRecovery", false); Set("_mySeat", "p0");
            var mine = new Group(); var theirs = new Group();
            int mineHandle = NetHost.HandleOf(mine), theirHandle = NetHost.HandleOf(theirs);
            NetCoop.NoteSquadOwner(mineHandle, "p0"); NetCoop.NoteSquadOwner(theirHandle, "p1");
            var controller = new Controller();
            controller.Selected.Add(mine); controller.All.Add(mine); controller.All.Add(theirs);
            typeof(NetOrders).GetField("_selectedSquads", Hidden).SetValue(null,
                typeof(Controller).GetField("Selected"));

            bool returned = false;
            bool vanilla = NetOrders.ReturnAllPrefix(controller, ref returned);
            check("Functional native: offline return-all preserves the original game operation",
                vanilla && mine.OrdersHandlers.Calls == 0 && theirs.OrdersHandlers.Calls == 0,
                "native allowed=" + vanilla + " local calls=" + mine.OrdersHandlers.Calls);

            var home = new Gameplay.Rebuilding.Towers.ConvoyStructure { Id = "native-host-home" };
            var foreign = new Gameplay.Rebuilding.Towers.ConvoyStructure { Id = "native-guest-home" };
            NetBases.Register("native-host-home", "p0", 0f, 0f, home);
            NetBases.Register("native-guest-home", "p1", 500f, 0f, foreign);
            Set("_hosting", true); NetCoop.Enter("p1");
            returned = false;
            bool intercepted = !NetOrders.ReturnAllPrefix(controller, ref returned);
            var order = mine.OrdersHandlers.Order as Gameplay.Units.Orders.MoveToConvoyStructureOrder;
            check("Functional native: installed host return-all resolves actual host handles and only its own headquarters",
                intercepted && returned && mine.OrdersHandlers.Calls == 1 && theirs.OrdersHandlers.Calls == 0
                    && order != null && ReferenceEquals(order.ConvoyStructure, home)
                    && mine.OrdersHandlers.Owner == "p0" && NetCoop.CurrentOwner == "p1",
                "mine calls=" + mine.OrdersHandlers.Calls + " other calls=" + theirs.OrdersHandlers.Calls);

            controller.Selected.Add(theirs); controller._gameKeysController.IsShifPressed = true;
            int before = mine.OrdersHandlers.Calls;
            bool local = NetOrders.IntentPrefix(controller, typeof(Controller).GetMethod("MoveToHqAllSquads"), new object[0]);
            order = mine.OrdersHandlers.Order as Gameplay.Units.Orders.MoveToConvoyStructureOrder;
            check("Functional native: selected host squads return to their own headquarters with the native Shift queue",
                !local && mine.OrdersHandlers.Calls == before + 1 && theirs.OrdersHandlers.Calls == 0
                    && order != null && ReferenceEquals(order.ConvoyStructure, home)
                    && !mine.OrdersHandlers.ClearOrders && mine.OrdersHandlers.Owner == "p0"
                    && NetCoop.CurrentOwner == "p1",
                "vanilla allowed=" + local + " mine calls=" + mine.OrdersHandlers.Calls);

            NetBases.Reset(); before = mine.OrdersHandlers.Calls;
            NetOrders.IntentPrefix(controller, typeof(Controller).GetMethod("MoveToHqAllSquads"), new object[0]);
            check("Functional native: a missing own headquarters never falls back to another player's headquarters",
                mine.OrdersHandlers.Calls == before && theirs.OrdersHandlers.Calls == 0,
                "calls before=" + before + " after=" + mine.OrdersHandlers.Calls);
        }
        finally
        {
            NetPatches.RemoveAll(); NetCoop.ResetSaveState(); NetBases.Reset(); NetGroups.Reset();
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            NetCoop.Enter(current);
        }
    }

    private static void Set(string name, object value)
    { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
}
