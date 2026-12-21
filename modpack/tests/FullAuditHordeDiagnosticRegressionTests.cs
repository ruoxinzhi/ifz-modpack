using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditHordeDiagnosticRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        var oldRoom = NetRoom.Snapshot;
        var oldPeers = NetPeerRegistry.Snapshot();
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Static);
        object oldHosting = hosting.GetValue(null);
        Action<string, object> set = (name, value) =>
        {
            FieldInfo field = typeof(NetHorde).GetField(name, Static);
            if (!saved.ContainsKey(field)) saved.Add(field, field.GetValue(null));
            field.SetValue(null, value);
        };
        try
        {
            NetHorde.ResetRoomTransient(false, false);
            HostRole(check, set);
            set("_harmony", new HarmonyLib.Harmony("ifz.audit.horde-diagnostic"));
            set("_suppress", true);
            set("_groupCharacters", typeof(HordeVisibilityRegressionTests.Group).GetProperty("Characters"));
            set("_groupIsVisible", typeof(HordeVisibilityRegressionTests.Group).GetField("_isVisible", Instance));
            set("_characterGameObject", typeof(HordeVisibilityRegressionTests.Character).GetProperty("gameObject"));
            set("_characterView", typeof(HordeVisibilityRegressionTests.Character).GetProperty("View"));
            set("_viewGameObject", typeof(HordeVisibilityRegressionTests.View).GetProperty("gameObject"));
            set("_characterIsInsideEnterable", typeof(HordeVisibilityRegressionTests.Character).GetMethod("IsInsideEnterable"));
            set("_gameObjectActiveSelf", typeof(HordeVisibilityRegressionTests.ObjectState).GetProperty("activeSelf"));
            set("_gameObjectActiveInHierarchy", typeof(HordeVisibilityRegressionTests.ObjectState).GetProperty("activeInHierarchy"));

            var indoor = Group(); indoor.Add(true, true, false);
            ExpectPending(check, "indoor groups retain native hidden models without a false alarm", indoor);
            check("Horde visibility: a native indoor hide is a completed, valid model state",
                Ensure(indoor), "a group may be visible while its passengers have no exposed models");
            check("Horde diagnostics: pending visibility never renders the full-ready verdict",
                !NetDiag.Page(false).Contains("✓ 全部就绪，可以放心玩。"), NetDiag.Page(false));

            var mounted = Group();
            mounted.VehicleHandler = new HordeVisibilityRegressionTests.VehicleHandler
                { Vehicle = new HordeVisibilityRegressionTests.Vehicle() };
            mounted.Add(false, false, false);
            ExpectPending(check, "vehicle groups do not demand visible passenger models", mounted);
            check("Horde visibility: native vehicle visibility does not require passenger models",
                Ensure(mounted), "Vehicle.Show is the native rendered object");

            var virtualFight = Group();
            virtualFight.Hideout = new HordeVisibilityRegressionTests.Hideout
                { MainGroup = virtualFight, Draft = new HordeVisibilityRegressionTests.HideoutDraft
                    { AssignMainGroupToVirtualFight = true } };
            virtualFight.Add(false, false, false);
            ExpectPending(check, "native hideout virtual combat is not reported as invisible characters", virtualFight);
            check("Horde visibility: native hideout virtual combat remains model-less by design",
                Ensure(virtualFight), "the original hideout fight owns invisible virtual members");

            var hidden = Group(); hidden.SetVisible(false); hidden.Add(false, false, false);
            ExpectPending(check, "native hidden groups remain unverified without a false model failure", hidden);
            ExpectPending(check, "a defeated wave does not leave a permanent visibility alarm", null);

            var visible = Group(); visible.Add(false, true, true);
            Track(visible);
            NetDiag.Item item = HordeItem();
            check("Horde diagnostics: active outdoor models produce actual visibility evidence",
                item.Ok && !item.NotNeeded, item.Detail);

            visible.Add(false, true, false);
            item = HordeItem();
            check("Horde diagnostics: one missing outdoor model remains an actionable failure",
                !item.Ok && !item.NotNeeded, item.Detail);

            visible.People.RemoveAt(1);
            set("_harmony", null); item = HordeItem();
            check("Horde diagnostics: visible models cannot hide missing guest hooks",
                !item.Ok && !item.NotNeeded, item.Detail);
            set("_harmony", new HarmonyLib.Harmony("ifz.audit.horde-diagnostic"));
            set("_suppress", false); item = HordeItem();
            check("Horde diagnostics: visible models cannot hide active guest spawning",
                !item.Ok && !item.NotNeeded, item.Detail);

            set("_suppress", true); set("_groupCharacters", null); item = HordeItem();
            check("Horde diagnostics: missing model bindings do not become a not-required result",
                !item.Ok && !item.NotNeeded, item.Detail);
        }
        finally
        {
            NetHorde.ResetRoomTransient(false, false);
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            NetRoom.Reset();
            foreach (NetRoom.Entry entry in oldRoom) NetRoom.Add(entry.Owner, entry.Session);
            NetPeerRegistry.ApplyRoster(oldPeers);
            hosting.SetValue(null, oldHosting);
        }
    }

    private static void HostRole(Action<string, bool, string> check, Action<string, object> set)
    {
        NetRoom.Reset();
        NetPeerRegistry.Reset();
        NetPeerRegistry.StartHost("host", "host-key");
        typeof(NetPatches).GetField("_hosting", Static).SetValue(null, true);
        set("_harmony", null);
        set("_hostHook", false);

        NetDiag.Item item = HordeItem(true);
        check("Horde diagnostics: a host with no guests waits for wave forwarding instead of reporting a fault",
            item.Pending && !item.Ok && !item.NotNeeded && item.Detail.Contains("客人"),
            item.Detail + " pending=" + item.Pending);

        NetRoom.Add("p1", new NetSession(NetRole.Host, "horde-diagnostic"));
        item = HordeItem(true);
        check("Horde diagnostics: an occupied host room requires the wave forwarding hook",
            !item.Pending && !item.Ok && !item.NotNeeded && item.Detail.Contains("钩子"),
            item.Detail + " pending=" + item.Pending);

        set("_harmony", new HarmonyLib.Harmony("ifz.audit.horde-host"));
        set("_hostHook", true);
        item = HordeItem(true);
        check("Horde diagnostics: an occupied host room passes once its wave hook is installed",
            item.Ok && !item.Pending && !item.NotNeeded, item.Detail);

        NetRoom.Reset();
        NetPeerRegistry.Reset();
        set("_harmony", null);
        set("_hostHook", false);
    }

    private static HordeVisibilityRegressionTests.Group Group()
    { var group = new HordeVisibilityRegressionTests.Group(); group.SetVisible(true); return group; }

    private static bool Ensure(object group)
    {
        MethodInfo method = typeof(NetHorde).GetMethod("EnsureVisible", Static);
        return method != null && (bool)method.Invoke(null, new[] { group });
    }

    private static void ExpectPending(Action<string, bool, string> check, string name,
        HordeVisibilityRegressionTests.Group group)
    {
        Track(group);
        NetDiag.Item item = HordeItem();
        bool pending = object.Equals(GameBridge.Member(item, "Pending"), true);
        check("Horde diagnostics: " + name, pending && !item.NotNeeded && !item.Ok
            && !NetHorde.DiagnosticHealthy, item.Detail);
    }

    private static NetDiag.Item HordeItem()
    { return HordeItem(false); }

    private static NetDiag.Item HordeItem(bool hosting)
    {
        foreach (NetDiag.Item item in NetDiag.Collect(hosting)) if (item.Label == "尸潮") return item;
        throw new InvalidOperationException("Missing horde diagnostic row");
    }

    private static void Track(HordeVisibilityRegressionTests.Group group)
    {
        IDictionary mirrors = (IDictionary)typeof(NetHorde).GetField("Mirrors", Static).GetValue(null);
        mirrors.Clear();
        if (group != null)
        {
            Type mirrorType = typeof(NetHorde).GetNestedType("MirrorWave", BindingFlags.NonPublic);
            object mirror = Activator.CreateInstance(mirrorType, true);
            ((IDictionary)mirrorType.GetField("Physical", Instance).GetValue(mirror)).Add("diagnostic-group", group);
            mirrors.Add("diagnostic-wave", mirror);
        }
        typeof(NetHorde).GetField("_receivedWaves", Static).SetValue(null, 1);
    }
}
