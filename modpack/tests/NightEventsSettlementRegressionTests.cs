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
        PresentationContracts(check);
        FieldInfo stockroomsField = typeof(GameBridge).GetField("_stockrooms", Hidden);
        object oldStockrooms = stockroomsField.GetValue(null);
        var stockrooms = new Controllers.StockroomsController();
        FakeResourcesContainer container = stockrooms.Container;
        List<NightEffectKind> committed = new List<NightEffectKind>();
        Action<NightEffectKind, float> oldSink = DisturbancePatches.EffectSink;
        object oldHudDisplay = typeof(ModPackHud).GetField("_display", Hidden).GetValue(null);
        object oldHudLine = typeof(ModPackHud).GetField("_line2", Hidden).GetValue(null);
        object oldHudHold = typeof(ModPackHud).GetField("_holdUntil", Hidden).GetValue(null);
        try
        {
            ModPackHud.Apply(new HudSection());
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
            ModPackHud.Apply(oldHudDisplay as HudSection);
            typeof(ModPackHud).GetField("_line2", Hidden).SetValue(null, oldHudLine);
            typeof(ModPackHud).GetField("_holdUntil", Hidden).SetValue(null, oldHudHold);
        }
    }

    private static void PresentationContracts(Action<string, bool, string> check)
    {
        bool wasArmed = DisturbanceDeck.Armed;
        DisturbanceSection oldSettings = DisturbanceDeck.Settings;
        try
        {
            var settings = new DisturbanceSection
            { SlowWorkPenalty = 0.10f, ExtraFoodBurn = 0.12f, BiggerHordeBonus = 0.15f, EffectHours = 12f };
            DisturbanceDeck.Arm(settings, 0);
            bool allCardsClear = true;
            string detail = "";
            foreach (NightCardSpec spec in DisturbanceDeck.Cards)
            {
                Decision decision = DisturbanceDeck.AsDecision(spec, 1);
                bool clear = decision != null && decision.Options.Count == 2
                    && !decision.Body.Contains("res_") && !decision.Options[0].Label.Contains("怕是")
                    && !decision.Options[1].Label.Contains("不管") && !decision.Options[1].Label.Contains("不开门")
                    && !decision.Options[0].Label.Contains("放半天假") && !decision.Options[1].Label.Contains("多开一顿饭");
                allCardsClear &= clear;
                if (!clear) detail = spec.Kind + ": " + (decision == null ? "missing" : decision.Body);
            }
            check("Night event copy: every card has two concrete player-facing choices and no internal resource ids",
                allCardsClear, detail);

            Decision leak = DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Leak), 1);
            Decision staticCard = DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Static), 1);
            Decision visitors = DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Visitors), 1);
            NightCardSpec blackoutSpec = DisturbanceDeck.Spec(NightCard.Blackout);
            bool exactEffects = leak.Body.Contains("25 口粮") && leak.Body.Contains("工作效率降低 10%（12 小时）")
                && staticCard.Body.Contains("尸群压力增加 15%（12 小时）")
                && visitors.Body.Contains("不会增加居民") && visitors.Body.Contains("2 药品")
                && blackoutSpec.A[0].Kind == NightEffectKind.TakeFuel
                && blackoutSpec.A[0].Amount == 12f
                && blackoutSpec.OptionA.Contains("消耗 12 份燃料")
                && DisturbanceDeck.AsDecision(blackoutSpec, 1).Body.Contains("口粮消耗增加 12%（12 小时）");
            check("Night event copy: configured percentages, duration, population, and resource choice match actual effects",
                exactEffects, "leak=" + leak.Body + " static=" + staticCard.Body + " visitors=" + visitors.Body);

            bool allEffectsDisclosed = leak.Body.Contains("消耗 6 木材")
                && leak.Body.Contains("损失 25 口粮")
                && DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Rats), 1).Body.Contains("消耗 8 口粮")
                && DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Rats), 1).Body.Contains("损失 30 口粮")
                && DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.DampAmmo), 1).Body.Contains("损失 20 发弹药")
                && DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Trader), 1).Body.Contains("交易消耗 20 口粮并获得 25 发弹药")
                && DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Trader), 1).Body.Contains("消耗 4 口粮")
                && staticCard.Body.Contains("工作效率降低 10%（12 小时）")
                && DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Fatigue), 1).Body.Contains("口粮消耗增加 12%（12 小时）")
                && visitors.Body.Contains("消耗 25 口粮并获得 2 药品");
            check("Night event copy: every resource trade and timed consequence is disclosed in the decision body",
                allEffectsDisclosed, "event copy omitted a configured amount or consequence");
        }
        finally
        {
            if (wasArmed && oldSettings != null) DisturbanceDeck.Arm(oldSettings, GameBridge.Day);
            else DisturbanceDeck.Disarm();
        }
    }
}
