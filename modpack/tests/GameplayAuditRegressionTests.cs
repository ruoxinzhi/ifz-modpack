using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.Units.Characters;
using Gameplay.Units.Equipment;
using UnityEngine;

public static class GameplayAuditRegressionTests
{
    private sealed class HumanFactionMember
    {
        public string Type { get; set; }
        public string Fraction { get; set; }
        public bool IsSoldier { get; set; }
        public bool IsChild { get; set; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        check("Audit 10 NPC AI is opt-in by default",
            !new NpcAiSection().Enabled,
            "defaultEnabled=" + new NpcAiSection().Enabled);

        check("性能：高人口会提高原版居民分片间隔",
            PerformanceEngine.SelectCharacterDivider(1000, 20, 16.7f) >= 40,
            "divider=" + PerformanceEngine.SelectCharacterDivider(1000, 20, 16.7f));
        check("性能：低人口不改变配置的原版分片",
            PerformanceEngine.SelectCharacterDivider(120, 20, 16.7f) == 20,
            "divider=" + PerformanceEngine.SelectCharacterDivider(120, 20, 16.7f));
        check("性能：居民同步缓存不会在短间隔重复扫描",
            !NetUnits.ShouldRefreshRosterCache(1.10f, 1.00f, 0.50f, false)
            && NetUnits.ShouldRefreshRosterCache(1.51f, 1.00f, 0.50f, false)
            && NetUnits.ShouldRefreshRosterCache(1.10f, 1.00f, 0.50f, true),
            "cache policy mismatch");
        check("性能：人物资料按周期刷新且不会每次同步都序列化",
            !NetUnits.ShouldRefreshDefinition(5f, 1f, 15f, false)
            && NetUnits.ShouldRefreshDefinition(16f, 1f, 15f, false)
            && NetUnits.ShouldRefreshDefinition(2f, 10f, 15f, true),
            "definition refresh policy mismatch");
        check("性能：战斗同步在千人规模限制单次检查量",
            NetCombat.ExaminationBudget(1000, 256) == 256
            && NetCombat.ExaminationBudget(80, 256) == 80
            && NetCombat.ExaminationBudget(0, 256) == 0,
            "combat examination budget mismatch");

        var savedBasesForDiag = NetBases.Export();
        NetBases.Reset();
        NetBases.Register("diag-host", "p0", 0f, 0f, new object());
        check("联机自检：客人没有确认自己的总部时不能判为双基地正常",
            !NetDiag.BasesReady(false, "p1", new[] { "p0", "p1" }),
            "guest base must be required");
        NetBases.Register("diag-guest", "p1", 1f, 1f, new object());
        check("联机自检：每个已就座玩家都有总部后才通过双基地检查",
            NetDiag.BasesReady(false, "p1", new[] { "p0", "p1" }),
            "both seats have bases");
        NetBases.Import(savedBasesForDiag);

        MethodInfo worldGate = typeof(ModPackRunner).GetMethod("ShouldAdvanceWorld",
            BindingFlags.Public | BindingFlags.Static);
        bool soloAdvances = worldGate != null
            && (bool)worldGate.Invoke(null, new object[] { false, false });
        bool hostAdvances = worldGate != null
            && (bool)worldGate.Invoke(null, new object[] { true, true });
        bool guestAdvances = worldGate != null
            && (bool)worldGate.Invoke(null, new object[] { true, false });
        check("联机权威：单机和房主推进世界，客机只读",
            worldGate != null && soloAdvances && hostAdvances && !guestAdvances,
            "gate=" + (worldGate != null) + " solo=" + soloAdvances
            + " host=" + hostAdvances + " guest=" + guestAdvances);

        var factions = new FactionSection { Enabled = true, InitialLoyalty = 0.2f };
        var player = new HumanFactionMember { Type = "Human", Fraction = "Player" };
        var npc = new HumanFactionMember { Type = "Human", Fraction = "Bandits" };

        check("Audit 5 NPC humans do not inherit player faction penalties",
            FactionControl.FactionOf(player, factions) == Faction.Workers
            && FactionControl.FactionOf(npc, factions) == Faction.None
            && Math.Abs(FactionControl.EfficiencyMultiplier(npc, 1, factions) - 1f) < 0.001f,
            "player=" + FactionControl.FactionOf(player, factions)
            + " npc=" + FactionControl.FactionOf(npc, factions)
            + " npcEfficiency=" + FactionControl.EfficiencyMultiplier(npc, 1, factions));

        FactionControl.Reset();
        DecisionPanel.Reset();
        var demandSettings = new FactionSection { InitialLoyalty = 0.6f, DaysBetweenDemands = 8 };
        FactionControl.OnDay(1, demandSettings);
        FactionControl.OnDay(9, demandSettings);
        GameBridge.CaptureStockrooms(new Controllers.StockroomsController());
        FactionControl.ResolveConcede(Faction.Workers, demandSettings);
        check("Audit 4 a failed concession payment is settled as refusal",
            FactionControl.Refused == 1 && FactionControl.Conceded == 0
            && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.56f) < 0.001f,
            "refused=" + FactionControl.Refused + " conceded=" + FactionControl.Conceded
            + " loyalty=" + FactionControl.Loyalty(Faction.Workers));
        FactionControl.Reset();
        DecisionPanel.Reset();

        var rationing = new RationingSection
        {
            Enabled = true,
            DaysForFullRations = 6f,
            DaysForHalfRations = 3f,
            HalfEfficiency = 0.5f,
            QuarterEfficiency = 0.25f
        };
        RationingPatches.Apply(new ModPackConfig { Enabled = true, Rationing = rationing });
        RationingState.Update(1f, 1, rationing);
        var efficiencyPostfix = typeof(RationingPatches).GetMethod("EfficiencyPostfix",
            new[] { typeof(object), typeof(float).MakeByRefType() });
        bool npcUnchanged = efficiencyPostfix != null;
        float npcEfficiency = 1f;
        float playerEfficiency = 1f;
        if (efficiencyPostfix != null)
        {
            object[] npcArgs = { npc, npcEfficiency };
            efficiencyPostfix.Invoke(null, npcArgs);
            npcEfficiency = (float)npcArgs[1];
            object[] playerArgs = { player, playerEfficiency };
            efficiencyPostfix.Invoke(null, playerArgs);
            playerEfficiency = (float)playerArgs[1];
        }
        check("Audit 5 rationing efficiency only affects Player characters",
            Math.Abs(npcEfficiency - 1f) < 0.001f
            && Math.Abs(playerEfficiency - 0.25f) < 0.001f,
            "npc=" + npcEfficiency + " player=" + playerEfficiency);
        RationingPatches.RemoveAll();

        DecisionPanel.Reset();
        int payouts = 0;
        ContractBoard.RewardSink = delegate { payouts++; return payouts > 1; };
        var contracts = new ContractSection
        {
            Enabled = true,
            DaysBetween = 3,
            DueDays = 3,
            FoodTarget = 120f,
            AmmoTarget = 90f,
            WoodTarget = 80f,
            LairsTarget = 4,
            NightsTarget = 3,
            RewardAmount = 30f
        };
        ContractBoard.Arm(contracts, 0);
        ContractBoard.OnDay(1, 100f, 50f, 40f, 0);
        ContractBoard.OnDay(3, 100f, 50f, 40f, 4);
        check("Audit 7 failed contract payout does not consume the task or report success",
            ContractBoard.Completed == 0 && ContractBoard.Active != null
            && DecisionPanel.Pending == 0,
            "completed=" + ContractBoard.Completed
            + " active=" + (ContractBoard.Active != null) + " queued=" + DecisionPanel.Pending);
        ContractBoard.OnDay(4, 100f, 50f, 40f, 4);
        check("Audit 7 a retained completed chore pays once and then reports success",
            ContractBoard.Completed == 1 && ContractBoard.Issued == 2
            && DecisionPanel.Pending == 1 && payouts == 2,
            "completed=" + ContractBoard.Completed + " issued=" + ContractBoard.Issued
            + " payouts=" + payouts + " queued=" + DecisionPanel.Pending);
        ContractBoard.Disarm();
        ContractBoard.RewardSink = null;
        DecisionPanel.Reset();

        MinefieldControl.Reset();
        MinefieldControl.Consume = delegate { return true; };
        MinefieldControl.EnemiesInRadius = delegate { return new List<object> { new object() }; };
        int detonations = 0;
        MinefieldControl.Detonate = delegate { detonations++; return 0; };
        MinefieldControl.TryPlace(Vector3.zero, 0f);
        MethodInfo mineTick = typeof(MinefieldControl).GetMethod("Tick",
            new[] { typeof(float), typeof(bool) });
        int whilePaused = -1;
        int afterResume = -1;
        if (mineTick != null)
        {
            whilePaused = (int)mineTick.Invoke(null, new object[] { 10f, true });
            afterResume = (int)mineTick.Invoke(null, new object[] { 10f, false });
        }
        check("Audit 8 mines wait through pause and detonate after resume",
            whilePaused == 0 && afterResume == 1 && detonations == 1,
            "paused=" + whilePaused + " resumed=" + afterResume + " detonations=" + detonations);
        MinefieldControl.Reset();

        ModPackHud.RemoveAll();
        ModPackHud.SetAction2("repair", "一键维修", delegate { });
        ModPackHud.SetAction2("minefield", "布地雷", delegate { });
        MethodInfo hideRepair = typeof(ModPackHud).GetMethod("HideAction2", new[] { typeof(string) });
        if (hideRepair != null) hideRepair.Invoke(null, new object[] { "repair" });
        List<KeyValuePair<string, Action>> remainingActions = ModPackHud.AvailableActions();
        check("Audit 8 hiding repair leaves the independent mine action available",
            hideRepair != null && remainingActions.Count == 1 && remainingActions[0].Key == "布地雷",
            "hideByLabel=" + (hideRepair != null) + " actions=" + remainingActions.Count);
        ModPackHud.RemoveAll();

        BaseDamageControl.Reset();
        var worldStructures = new List<object> { new object(), new object(), new object(), new object() };
        object owned = worldStructures[0];
        FieldInfo repairEligibility = typeof(BaseDamageControl).GetField("IsRepairable",
            BindingFlags.Public | BindingFlags.Static);
        if (repairEligibility != null)
            repairEligibility.SetValue(null, new Func<object, bool>(delegate(object item)
            { return ReferenceEquals(item, owned); }));
        BaseDamageControl.Structures = delegate { return worldStructures; };
        BaseDamageControl.HealthRatio = delegate { return 0.5f; };
        BaseDamageControl.LabelOf = delegate { return "围墙"; };
        int repairableCount = BaseDamageControl.Scan();
        check("Audit 3 repair ledger excludes unclaimed and other-player structures",
            repairEligibility != null && repairableCount == 1
            && ReferenceEquals(BaseDamageControl.Damaged[0].Structure, owned),
            "eligibilityProvider=" + (repairEligibility != null) + " listed=" + repairableCount);
        BaseDamageControl.Reset();

        InfectionPatches.RemoveAll();
        var outbreakOnly = new EventSection
        {
            Enabled = true,
            MinDaysBetweenEvents = 1,
            MaxDaysBetweenEvents = 1,
            EventHour = 9,
            SupplyDropWeight = 0f,
            HerdSurgeWeight = 0f,
            OutbreakWeight = 1f,
            ReprieveWeight = 0f,
            ColdSnapWeight = 0f
        };
        ColonyEventDirector.Arm(outbreakOnly, 0);
        ColonyEventType unavailableOutbreak = ColonyEventDirector.OnHour(1, 9, 3600f, 0.5f, 0f);
        check("Audit 9 outbreak-only events are skipped when infection is disabled",
            unavailableOutbreak == ColonyEventType.None
            && ColonyEventDirector.CountOf(ColonyEventType.Outbreak) == 0,
            "event=" + unavailableOutbreak + " outbreakCount="
            + ColonyEventDirector.CountOf(ColonyEventType.Outbreak));
        ColonyEventDirector.Disarm();

        SecurityPatches.RemoveAll();
        ContractPatches.RemoveAll();
        GameBridge.ClearResolveCache();
        var stockrooms = new Controllers.StockroomsController();
        stockrooms.Container.ForceAddResource(Gameplay.GameResources.ResourceID.res_food_rations,
            100f, Gameplay.GameResources.ResourceAddReason.None);
        stockrooms.Container.ForceAddResource(Gameplay.GameResources.ResourceID.res_ammo,
            50f, Gameplay.GameResources.ResourceAddReason.None);
        stockrooms.Container.ForceAddResource(Gameplay.GameResources.ResourceID.res_wood,
            40f, Gameplay.GameResources.ResourceAddReason.None);
        GameBridge.CaptureStockrooms(stockrooms);
        Controllers.Time.TimeController.Day = 4;
        Controllers.Time.TimeController.GameplayTime = 100f;
        var noSecurityContracts = new ContractSection
        {
            Enabled = true, DaysBetween = 3, DueDays = 3, FoodTarget = 120f,
            AmmoTarget = 90f, WoodTarget = 80f, LairsTarget = 4, NightsTarget = 3,
            RewardAmount = 30f
        };
        ContractPatches.Apply(new ModPackConfig
        {
            Enabled = true,
            Contracts = noSecurityContracts,
            Security = new SecuritySection { Enabled = false }
        });
        Controllers.Time.TimeController.Day = 5;
        Controllers.Time.TimeController.GameplayTime = 200f;
        ContractPatches.Tick();
        check("Audit 9 lair-clearing chores are not issued without the security layer",
            ContractBoard.Active != null && ContractBoard.Active.Kind != ContractKind.ClearLairs,
            "kind=" + (ContractBoard.Active == null ? "none" : ContractBoard.Active.Kind.ToString()));
        ContractPatches.RemoveAll();
        GameBridge.ClearResolveCache();

        DecisionPanel.Reset();
        int nightEffects = 0;
        DecisionPanel.Push(new Decision
        {
            Id = "night_12",
            Options = { new DecisionOption { Label = "apply", Resolve = delegate { nightEffects++; } } }
        });
        DecisionPanel.Push(new Decision
        {
            Id = "faction_13",
            Options = { new DecisionOption { Label = "keep", Resolve = delegate { } } }
        });
        DecisionPanel.Tick();
        MethodInfo cancelNight = typeof(DecisionPanel).GetMethod("RemoveByIdPrefix",
            new[] { typeof(string) });
        int removedNight = cancelNight == null ? 0
            : (int)cancelNight.Invoke(null, new object[] { "night_" });
        bool currentIsFaction = DecisionPanel.Current != null && DecisionPanel.Current.Id == "faction_13";
        bool factionSettled = DecisionPanel.Choose(0);
        check("Audit 12 disabling night events discards their card but preserves other decisions",
            cancelNight != null && removedNight == 1 && currentIsFaction && factionSettled
            && nightEffects == 0,
            "cancelApi=" + (cancelNight != null) + " removed=" + removedNight
            + " factionCurrent=" + currentIsFaction + " nightEffects=" + nightEffects);
        DecisionPanel.Reset();

        EnvironmentModel.Reset();
        EnvironmentModel.Configure(new WeatherSection { Enabled = true });
        UnityEngine.GameObject destroyedWeather = new UnityEngine.GameObject("old-weather");
        EnvironmentModel.Capture(destroyedWeather);
        UnityEngine.Object.Destroy(destroyedWeather);
        EnvironmentModel.Refresh(true);
        check("Audit 11 weather sampling drops a destroyed scene controller",
            ReferenceEquals(EnvironmentModel.Controller, null) && !EnvironmentModel.Valid,
            "controllerCleared=" + ReferenceEquals(EnvironmentModel.Controller, null)
            + " valid=" + EnvironmentModel.Valid);

        FieldInfo hqCache = typeof(ExpeditionPatches).GetField("_hqController",
            BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo readHq = typeof(ExpeditionPatches).GetMethod("TryHqPosition",
            BindingFlags.NonPublic | BindingFlags.Static);
        UnityEngine.GameObject destroyedHq = new UnityEngine.GameObject("old-hq-controller");
        if (hqCache != null) hqCache.SetValue(null, destroyedHq);
        UnityEngine.Object.Destroy(destroyedHq);
        bool hqRead = true;
        if (readHq != null) hqRead = (bool)readHq.Invoke(null, new object[] { Vector3.zero });
        bool hqCleared = hqCache != null && ReferenceEquals(hqCache.GetValue(null), null);
        check("Audit 11 expedition depth drops a destroyed HQ controller",
            hqCache != null && readHq != null && !hqRead && hqCleared,
            "read=" + hqRead + " cacheCleared=" + hqCleared);
        if (hqCache != null) hqCache.SetValue(null, null);
        EnvironmentModel.Reset();

        NoisePatches.RemoveAll();
        NoisePatches.Apply(new ModPackConfig
        {
            Enabled = true,
            Noise = new NoiseSection { Enabled = true, NoisePerShot = 6f, NoisePerMelee = 1f }
        });
        try
        {
            NoisePatches.AttackPostfix(new CharacterFightHandler(npc), new Weapon { IsMelee = false });
            float npcHeat = NoiseHeat.Heat;
            NoisePatches.AttackPostfix(new CharacterFightHandler(player), new Weapon { IsMelee = false });
            check("Audit 6 NPC gunfire is excluded while player gunfire raises noise",
                npcHeat == 0f && Math.Abs(NoiseHeat.Heat - 6f) < 0.001f,
                "afterNpc=" + npcHeat + " afterPlayer=" + NoiseHeat.Heat);
        }
        finally
        {
            NoisePatches.RemoveAll();
        }
    }
}
