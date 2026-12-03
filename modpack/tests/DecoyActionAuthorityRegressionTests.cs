using System;
using System.Collections;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;
using Gameplay.Units;

internal static class DecoyActionAuthorityRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        FieldInfo sessionField = Field(typeof(NetPatches), "_session");
        FieldInfo hostingField = Field(typeof(NetPatches), "_hosting");
        FieldInfo stockroomsField = Field(typeof(GameBridge), "_stockrooms");
        FieldInfo containerField = Field(typeof(GameBridge), "_pContainer");
        object oldSession = sessionField.GetValue(null), oldHosting = hostingField.GetValue(null);
        object oldStockrooms = stockroomsField.GetValue(null), oldContainer = containerField.GetValue(null);
        IDictionary resolved = (IDictionary)Field(typeof(GameBridge), "Resolved").GetValue(null);
        IDictionary resolvedAt = (IDictionary)Field(typeof(GameBridge), "ResolvedAt").GetValue(null);
        Type squadsType = typeof(SquadsController);
        bool hadController = resolved.Contains(squadsType), hadTime = resolvedAt.Contains(squadsType);
        object oldController = resolved[squadsType], oldTime = resolvedAt[squadsType];
        var client = new NetSession(NetRole.Client, ModPackInfo.Version);
        try
        {
            sessionField.SetValue(null, null); hostingField.SetValue(null, false);
            var rooms = new Controllers.StockroomsController();
            GameBridge.CaptureStockrooms(rooms);
            containerField.SetValue(null, null);
            var squads = new SquadsController();
            squads.StubSelected.Add(new Group());
            resolved[squadsType] = squads; resolvedAt[squadsType] = UnityEngine.Time.unscaledTime;
            var section = new DecoySection { AmmoPerHour = 8f };
            var config = new ModPackConfig { Enabled = true, Decoy = section };

            Action normal = Present(config, rooms);
            if (normal != null) normal();
            check("诱饵入口：当前单机操作正常扣首小时弹药并启动",
                normal != null && DecoyControl.Active && Ammo(rooms) == 92f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);

            Action guestStale = Present(config, rooms);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, NetPhase.Active);
            sessionField.SetValue(null, client);
            if (guestStale != null) guestStale();
            check("诱饵入口：成为客机后旧菜单不能本地扣弹药或启动",
                guestStale != null && !DecoyControl.Active && Ammo(rooms) == 100f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);
            sessionField.SetValue(null, null);

            Action disabledStale = Present(config, rooms);
            DecoyPatches.RemoveAll();
            if (disabledStale != null) disabledStale();
            check("诱饵入口：停用模块后旧菜单不能继续扣弹药",
                disabledStale != null && !DecoyControl.Active && Ammo(rooms) == 100f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);

            Action previousWorld = Present(config, rooms);
            DecoyPatches.ResetSession();
            DecoyInput.Poll(section);
            Action currentWorld = FindStart();
            if (previousWorld != null) previousWorld();
            bool oldIgnored = !DecoyControl.Active && Ammo(rooms) == 100f;
            if (currentWorld != null) currentWorld();
            check("诱饵入口：换局后旧回调失效而新菜单仍可正常操作",
                previousWorld != null && currentWorld != null && oldIgnored
                && DecoyControl.Active && Ammo(rooms) == 92f,
                "oldIgnored=" + oldIgnored + " ammo=" + Ammo(rooms));

            Present(config, rooms);
            var replacement = new DecoySection { AmmoPerHour = 20f };
            DecoyPatches.Apply(new ModPackConfig { Enabled = true, Decoy = replacement });
            DecoyInput.ToggleNow(section);
            check("诱饵入口：重新配置后拒绝旧配置启动",
                !DecoyControl.Active && Ammo(rooms) == 100f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);
        }
        finally
        {
            DecoyPatches.RemoveAll(); ModPackHud.HideAction(); client.Dispose();
            sessionField.SetValue(null, oldSession); hostingField.SetValue(null, oldHosting);
            stockroomsField.SetValue(null, oldStockrooms); containerField.SetValue(null, oldContainer);
            if (hadController) resolved[squadsType] = oldController; else resolved.Remove(squadsType);
            if (hadTime) resolvedAt[squadsType] = oldTime; else resolvedAt.Remove(squadsType);
        }
    }

    private static Action Present(ModPackConfig config, Controllers.StockroomsController rooms)
    {
        DecoyPatches.Apply(config);
        rooms.Container.Resources[ResourceID.res_ammo] = 100f;
        DecoyInput.Poll(config.Decoy);
        return FindStart();
    }

    private static Action FindStart()
    {
        foreach (var action in ModPackHud.AvailableActions())
            if (action.Key == "布诱饵") return action.Value;
        return null;
    }

    private static float Ammo(Controllers.StockroomsController rooms)
    { return rooms.Container.GetResourceQuantity(ResourceID.res_ammo); }
    private static FieldInfo Field(Type owner, string name) { return owner.GetField(name, Hidden); }
}
