using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;

internal static class NightEventsSettlementRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        FieldInfo stockroomsField = typeof(GameBridge).GetField("_stockrooms", Hidden);
        object oldStockrooms = stockroomsField.GetValue(null);
        var stockrooms = new Controllers.StockroomsController();
        FakeResourcesContainer container = stockrooms.Container;
        List<NightEffectKind> committed = new List<NightEffectKind>();
        Action<NightEffectKind, float> oldSink = DisturbancePatches.EffectSink;
        try
        {
            GameBridge.CaptureStockrooms(stockrooms);
            container.Resources[ResourceID.res_food_rations] = 100f;
            container.Resources[ResourceID.res_ammo] = 5f;
            DisturbancePatches.EffectSink = (kind, amount) => committed.Add(kind);

            int success = DisturbancePatches.ApplyEffects(new[]
            {
                new NightEffect(NightEffectKind.TakeFood, 20f),
                new NightEffect(NightEffectKind.GiveAmmo, 25f)
            }, 200f);
            check("Night event settlement: a successful exchange commits both stock changes and receipts",
                success == 2 && container.GetResourceQuantity(ResourceID.res_food_rations) == 80f
                    && container.GetResourceQuantity(ResourceID.res_ammo) == 30f
                    && committed.Count == 2,
                "applied=" + success + " food=" + container.GetResourceQuantity(ResourceID.res_food_rations)
                    + " ammo=" + container.GetResourceQuantity(ResourceID.res_ammo)
                    + " receipts=" + committed.Count);

            container.Resources[ResourceID.res_food_rations] = 100f;
            container.Resources[ResourceID.res_ammo] = 5f;
            container.FailNextAdd = ResourceID.res_ammo;
            committed.Clear();
            int rejected = DisturbancePatches.ApplyEffects(new[]
            {
                new NightEffect(NightEffectKind.TakeFood, 20f),
                new NightEffect(NightEffectKind.GiveAmmo, 25f)
            }, 201f);
            check("Night event settlement: failed incoming goods refund prior payment and emit no success receipt",
                rejected == 0 && container.GetResourceQuantity(ResourceID.res_food_rations) == 100f
                    && container.GetResourceQuantity(ResourceID.res_ammo) == 5f && committed.Count == 0,
                "applied=" + rejected + " food=" + container.GetResourceQuantity(ResourceID.res_food_rations)
                    + " ammo=" + container.GetResourceQuantity(ResourceID.res_ammo)
                    + " receipts=" + committed.Count);
            check("Night event settlement: an incoming-resource shortfall tells the player the shortage and refund outcome",
                ModPackHud.Text.Contains("容量不足") && ModPackHud.Text.Contains("退回"), ModPackHud.Text);

            container.Resources[ResourceID.res_food_rations] = 100f;
            container.Resources[ResourceID.res_wood] = 15f;
            container.FailNextAdd = ResourceID.res_ammo;
            committed.Clear();
            int partial = DisturbancePatches.ApplyEffects(new[]
            {
                new NightEffect(NightEffectKind.TakeFood, 20f),
                new NightEffect(NightEffectKind.TakeWood, 10f),
                new NightEffect(NightEffectKind.GiveAmmo, 25f)
            }, 202f);
            check("Night event settlement: a later resource failure rolls back every earlier payment",
                partial == 0 && container.GetResourceQuantity(ResourceID.res_food_rations) == 100f
                    && container.GetResourceQuantity(ResourceID.res_wood) == 15f && committed.Count == 0,
                "applied=" + partial + " food=" + container.GetResourceQuantity(ResourceID.res_food_rations)
                    + " wood=" + container.GetResourceQuantity(ResourceID.res_wood)
                    + " receipts=" + committed.Count);
        }
        finally
        {
            DisturbancePatches.EffectSink = oldSink;
            stockroomsField.SetValue(null, oldStockrooms);
        }
    }
}
