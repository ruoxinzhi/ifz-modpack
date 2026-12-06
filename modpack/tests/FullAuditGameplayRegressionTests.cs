using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;
using UnityEngine;

internal static class FullAuditGameplayRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static object Invoke(Type type, string method, params object[] args)
    {
        MethodInfo member = type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        return member == null ? null : member.Invoke(null, args);
    }

    public static void Run(Action<string, bool, string> check)
    {
        int day = Controllers.Time.TimeController.Day;
        float now = Controllers.Time.TimeController.GameplayTime;
        try
        {
            RaidGrace(check); ReloadLedgers(check); MineHostility(check);
            TradeStock(check); SolarContext(check); DecoyRelease(check);
        }
        finally
        {
            GameplayPatches.RemoveAll(); SecurityPatches.RemoveAll(); ContractPatches.RemoveAll();
            MinefieldPatches.RemoveAll(); TradePatches.RemoveAll(); SolarTermPatches.RemoveAll();
            WeatherPatches.RemoveAll(); DecoyPatches.RemoveAll();
            Controllers.Time.TimeController.Day = day; Controllers.Time.TimeController.GameplayTime = now;
        }
    }

    private static void RaidGrace(Action<string, bool, string> check)
    {
        var section = new GameplaySection { NightRaids = true, QuietEscalation = false,
            RaidChancePerHour = 1f, MinHoursBetweenRaids = 2 };
        Controllers.Time.TimeController.Day = 5; ThreatDirector.Arm(section);
        ThreatDirector.Evaluate(1f, 22, 1f, 0f);
        check("Full audit raid grace: loading a day-five city does not restart the new-city protection",
            ThreatDirector.Evaluate(4f, 22, 1f, 0f) == RaidDecision.NightRaid,
            "native TimeController.Init resets GameplayTime to zero but preserves saved Day");
        Controllers.Time.TimeController.Day = 1; ThreatDirector.Arm(section);
        ThreatDirector.Evaluate(1f, 22, 1f, 0f);
        check("Full audit raid grace: a real new city keeps its opening protection",
            ThreatDirector.Evaluate(4f, 22, 1f, 0f) == RaidDecision.None, "the first two game days remain protected");
    }

    private static void ReloadLedgers(Action<string, bool, string> check)
    {
        var cfg = new ModPackConfig(); SecurityPatches.Apply(cfg); SecurityPatches.ResetSession();
        SecurityControl.OnLairCleared(cfg.Security); SecurityControl.OnLairCleared(cfg.Security);
        SecurityControl.OnRaidLanded(cfg.Security);
        SecurityControl.DecayToDay(5, cfg.Security); SecurityControl.DecayToDay(7, cfg.Security);
        SecurityPatches.Apply(new ModPackConfig());
        check("Full audit hot reload: reapplying enabled security preserves spent and decayed rating",
            Math.Abs(SecurityControl.Security - 0.14f) < 0.001f
                && SecurityControl.LairsCleared == 2 && SecurityControl.Breaches == 1,
            "reinstalling hooks is not a native world boundary");
        ContractPatches.Apply(cfg); ContractBoard.Arm(cfg.Contracts, 1);
        ContractBoard.OnDay(2, -1f, -1f, -1f, -1, 20f);
        Contract saved = ContractBoard.Active;
        ContractPatches.Apply(new ModPackConfig());
        check("Full audit hot reload: an enabled chore retains its target and deadline",
            saved != null && ReferenceEquals(saved, ContractBoard.Active) && ContractBoard.Issued == 1
                && ContractBoard.NextIssueDay == 5, "an unrelated config reload cannot cancel an active objective");
    }

    internal sealed class MinePerson
    { public Gameplay.Units.Health Health { get; } = new Gameplay.Units.Health(); }
    internal enum MineFraction { Player, Infected, Immigrants, Army }
    internal enum MineAffiliation { Own, Hostile, Neutral, Indifferent }
    internal sealed class MineAffiliations
    {
        public MineAffiliation Relation;
        public MineAffiliation Get(MineFraction fraction) { return Relation; }
    }
    internal sealed class MineGroup
    {
        public Vector3 Position { get; set; }
        public MineAffiliations AffiliationProvider { get; } = new MineAffiliations();
        public List<MinePerson> Characters { get; } = new List<MinePerson>();
        public bool IsEmpty() { return Characters.Count == 0; }
    }
    internal sealed class MineGroups
    { public List<MineGroup> Groups { get; } = new List<MineGroup>(); }

    private static void MineHostility(Action<string, bool, string> check)
    {
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        IDictionary instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        var savedTypes = new Dictionary<string, object>();
        foreach (string name in new[] { "Gameplay.Units.Group", "Gameplay.Units.Enemy.GroupsController" })
            savedTypes[name] = types.Contains(name) ? types[name] : null;
        try
        {
            types["Gameplay.Units.Group"] = typeof(MineGroup);
            types["Gameplay.Units.Enemy.GroupsController"] = typeof(MineGroups);
            var groups = new MineGroups();
            instances[typeof(MineGroups)] = groups; times[typeof(MineGroups)] = Time.unscaledTime;
            MinefieldPatches.Apply(new ModPackConfig()); MinefieldControl.Consume = delegate { return true; };
            var neutral = new MineGroup(); neutral.AffiliationProvider.Relation = MineAffiliation.Neutral; neutral.Characters.Add(new MinePerson());
            var friendly = new MineGroup(); friendly.AffiliationProvider.Relation = MineAffiliation.Indifferent; friendly.Characters.Add(new MinePerson());
            groups.Groups.Add(neutral); groups.Groups.Add(friendly);
            MinefieldControl.TryPlace(Vector3.zero, 10f);
            int harmless = MinefieldControl.Tick(20f);
            check("Full audit mines: neutral migrants and friendly NPCs cannot trigger player mines",
                harmless == 0 && MinefieldControl.Mines.Count == 1
                    && neutral.Characters[0].Health.Hp == 100f && friendly.Characters[0].Health.Hp == 100f,
                "Enemy.GroupsController contains every non-player fraction, not only enemies");
            var enemy = new MineGroup(); enemy.AffiliationProvider.Relation = MineAffiliation.Hostile; enemy.Characters.Add(new MinePerson());
            groups.Groups.Add(enemy);
            if (MinefieldControl.Mines.Count == 0) MinefieldControl.TryPlace(Vector3.zero, 20f);
            MinefieldControl.Tick(30f);
            check("Full audit mines: a hostile group detonates the mine without collateral NPC damage",
                enemy.Characters[0].Health.Hp == 10f && neutral.Characters[0].Health.Hp == 100f
                    && friendly.Characters[0].Health.Hp == 100f, "the damage query must enforce the same hostility boundary as the trigger");
        }
        finally
        {
            MinefieldPatches.RemoveAll();
            foreach (var entry in savedTypes) if (entry.Value == null) types.Remove(entry.Key); else types[entry.Key] = entry.Value;
            instances.Remove(typeof(MineGroups)); times.Remove(typeof(MineGroups));
        }
    }

    internal sealed class Trader
    { public ResourcesContainer ResourcesToTrade { get; } = new ResourcesContainer(); }
    internal sealed class TradingContext
    {
        public Trader _currentContractor;
        public ResourcesContainer _vendorOffer;
    }

    private static void TradeStock(Action<string, bool, string> check)
    {
        TradePatches.Apply(new ModPackConfig { Trade = new TradeSection { Enabled = true } });
        check("Full audit trade: pricing is scoped by the native offer consumer",
            HarmonyLib.Harmony.Active.Contains("ifz.modpack.trade|Trade.TradingController.UpdateOffer|True|False"),
            "the helper receives only offers; the controller owns the actual contractor stock");
        var data = new Data.Resorces.ResourcesDataContainer { Resources = new[] {
            new Data.Resorces.ResourceData(ResourceID.res_wood) { BaseTradeValue = 1f },
            new Data.Resorces.ResourceData(ResourceID.res_ammo) { BaseTradeValue = 1f } } };
        var helper = new Trade.TradeHelper(data, new Trade.VendorConfig());
        var player = new ResourcesContainer(); player.Resources[ResourceID.res_wood] = 100f;
        var offer = new ResourcesContainer(); offer.Resources[ResourceID.res_ammo] = 100f;
        var context = new TradingContext { _currentContractor = new Trader(), _vendorOffer = offer };
        context._currentContractor.ResourcesToTrade.Resources[ResourceID.res_wood] = 400f;
        object[] enter = { context, null }; Invoke(typeof(TradePatches), "OfferContextPrefix", enter);
        object result = helper.GetAttractiveness(player, offer);
        TradePatches.GetAttractivenessPostfix(helper, player, offer, ref result);
        Invoke(typeof(TradePatches), "OfferContextFinalizer", enter[1], null);
        check("Full audit trade: stocked goods use the contractor inventory instead of the requested offer",
            result.Equals(Trade.OfferType.Unacceptable) && Math.Abs(Trade.VendorConfig.LastRatio - 0.6f) < 0.001f,
            "400 stocked wood against 100 offered wood means factor 0.6 even when the vendor only offers ammo");
        context._currentContractor.ResourcesToTrade.Resources[ResourceID.res_wood] = 300f;
        offer.Resources.Clear(); offer.Resources[ResourceID.res_wood] = 100f;
        enter = new object[] { context, null }; Invoke(typeof(TradePatches), "OfferContextPrefix", enter);
        result = helper.GetAttractiveness(player, offer);
        TradePatches.GetAttractivenessPostfix(helper, player, offer, ref result);
        Invoke(typeof(TradePatches), "OfferContextFinalizer", enter[1], null);
        check("Full audit trade: moving merchant goods into an offer does not erase them from merchant stock",
            result.Equals(Trade.OfferType.Unacceptable) && Math.Abs(Trade.VendorConfig.LastRatio - 0.6f) < 0.001f,
            "300 remaining wood plus 100 reserved in the offer is still 400 merchant-owned wood");
        result = helper.GetAttractiveness(player, offer);
        TradePatches.GetAttractivenessPostfix(helper, player, offer, ref result);
        check("Full audit trade: helper calls outside a trade context retain the native quote",
            result.Equals(Trade.OfferType.Acceptable) && Math.Abs(Trade.VendorConfig.LastRatio - 1f) < 0.001f,
            "the scoped inventory cannot leak to the next unrelated quote");
    }

    private static float CropYield(object structure, bool ui = false)
    {
        var work = new Gameplay.Production.ProductionWork { Structure = (Gameplay.Rebuilding.Structure)structure };
        object consumer = ui ? (object)new UI.InfoPanels.NestedUIElements.ProductionBar { _productionWork = work } : work;
        object[] enter = { consumer, null };
        Invoke(typeof(SolarTermPatches), "ProfitContextPrefix", enter);
        var pairs = new List<KeyValuePair<Data.Resorces.ResourceData, float>> {
            new KeyValuePair<Data.Resorces.ResourceData, float>(new Data.Resorces.ResourceData(ResourceID.res_grain), 10f) };
        SolarTermPatches.ProfitPostfix(pairs);
        Invoke(typeof(SolarTermPatches), "ProfitContextFinalizer", enter[1], null);
        return pairs[0].Value;
    }

    private static void SolarContext(Action<string, bool, string> check)
    {
        var cfg = new ModPackConfig { Weather = new WeatherSection { Enabled = false } };
        SolarTermPatches.Apply(cfg); SolarTermPatches.ForceDayForTest(310); SolarTermPatches.Tick();
        bool consumers = true;
        foreach (string name in new[] { "Gameplay.Production.ProductionWork.CanExecute",
            "Gameplay.Production.ProductionWork.CanStoreProductionProfit", "Gameplay.Production.ProductionWork.ProduceResources",
            "UI.InfoPanels.NestedUIElements.ProductionBar.RefreshBar", "UI.InfoPanels.NestedUIElements.ProductionPanel.SetProduction" })
            consumers &= HarmonyLib.Harmony.Active.Contains("ifz.modpack.solarterm|" + name + "|True|False");
        check("Full audit solar yield: harvest, storage checks and native production UI carry structure context",
            consumers, "all three work consumers and both production display consumers must be scoped");
        var field = new Gameplay.Rebuilding.Farmlands.Farmland();
        var greenhouse = new Gameplay.Rebuilding.Farmlands.Farmland { _objectAppearance = new Gameplay.Rebuilding.Farmlands.GreenhouseAppearance() };
        check("Full audit solar yield: a winter greenhouse keeps its full harvest while open farmland scales",
            Math.Abs(CropYield(field) - 4.5f) < 0.001f && Math.Abs(CropYield(greenhouse) - 10f) < 0.001f,
            "GreenhouseImmune covers the actual harvest as well as the work-speed getter");
        check("Full audit solar yield: non-farmland crop production is not seasonally rewritten",
            Math.Abs(CropYield(new Gameplay.Rebuilding.Structure()) - 10f) < 0.001f,
            "resource IDs alone cannot identify agricultural production");
        check("Full audit solar yield: the native production bar matches the actual field and greenhouse harvest",
            Math.Abs(CropYield(field, true) - 4.5f) < 0.001f && Math.Abs(CropYield(greenhouse, true) - 10f) < 0.001f,
            "shared ProductionData assets cannot carry one building's immunity globally");
        SolarTermPatches.ClearForcedDay();
        IDictionary resolved = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        Type type = typeof(Controllers.Weather.WeatherController);
        object old = resolved.Contains(type) ? resolved[type] : null, oldTime = times.Contains(type) ? times[type] : null;
        try
        {
            var weather = new Controllers.Weather.WeatherController { _timeController = new Controllers.Time.TimeControllerState { DayOfYearInGame = 310 } };
            weather.CurrentWeather.temperature = -8f;
            resolved[type] = weather; times[type] = Time.unscaledTime;
            Controllers.Time.TimeController.Day = 5;
            WeatherPatches.RemoveAll(); SolarTermPatches.Apply(cfg); SolarTermPatches.Tick();
            check("Full audit solar independence: disabling weather mechanics preserves the native calendar and frost sample",
                SolarTermPatches.DayOfYear() == 310 && Math.Abs(SolarTermPatches.Temperature + 8f) < 0.001f,
                "Day=5 is colony age; native DayOfYear=310 and temperature=-8 remain authoritative");
        }
        finally
        {
            if (old == null) resolved.Remove(type); else resolved[type] = old;
            if (oldTime == null) times.Remove(type); else times[type] = oldTime;
        }
    }

    private static void DecoyRelease(Action<string, bool, string> check)
    {
        var cfg = new ModPackConfig { Decoy = new DecoySection { AmmoPerHour = 0f, CooldownHours = 0f } };
        DecoyPatches.Apply(cfg);
        var bait = new Gameplay.Units.Group(); var enemy = new Gameplay.Units.Group();
        DecoyControl.TryStart(bait, cfg.Decoy, 10f, 100f); DecoyPatches.AddPostfix(enemy);
        bool redirected = ReferenceEquals(enemy.TargetHandler.LastTarget, bait);
        DecoyControl.Stop("manual", 20f, cfg.Decoy);
        check("Full audit decoy: ending a decoy releases the permanent target it installed",
            redirected && !ReferenceEquals(enemy.TargetHandler.LastTarget, bait),
            "the native sunrise handler only clears HQ structure targets, never a squad decoy");
        DecoyControl.TryStart(bait, cfg.Decoy, 21f, 100f); DecoyPatches.AddPostfix(enemy);
        object temporary = new object(); enemy.TargetHandler.SetTarget(temporary, true, true);
        DecoyControl.Stop("manual", 22f, cfg.Decoy);
        bool temporaryKept = ReferenceEquals(enemy.TargetHandler.LastTarget, temporary);
        enemy.TargetHandler.SetTarget(null, true, true);
        check("Full audit decoy: ending under a temporary target removes the hidden absolute decoy without replacing the temporary target",
            temporaryKept && enemy.TargetHandler.LastTarget == null,
            "native SetTarget(null, temporary:true) restores the absolute target; a cancelled decoy must not return");
        DecoyControl.TryStart(bait, cfg.Decoy, 30f, 100f); DecoyPatches.AddPostfix(enemy);
        object replacement = new object(); enemy.TargetHandler.SetTarget(replacement, false, true);
        DecoyPatches.RemoveAll();
        check("Full audit decoy: teardown preserves targets superseded by another system",
            ReferenceEquals(enemy.TargetHandler.LastTarget, replacement), "cleanup owns only the target it installed");
    }
}

namespace UI.InfoPanels.NestedUIElements
{
    internal sealed class ProductionBar
    {
        public Gameplay.Production.ProductionWork _productionWork;
        public void RefreshBar() { }
    }
    internal sealed class ProductionPanel
    {
        private void SetProduction(Gameplay.Production.ProductionWork productionWork, bool isProductionLimited) { }
    }
}
