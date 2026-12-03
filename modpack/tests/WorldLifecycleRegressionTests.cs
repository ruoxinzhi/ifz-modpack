using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

public static class WorldLifecycleRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        NoiseAndSecurity(check);
        ColonyEvents(check);
        NightEffects(check);
        Contracts(check);
        Mines(check);
        Decoys(check);
        CombatEffects(check);
        EconomyEffects(check);
        StructureLedger(check);
        SceneState(check);
    }

    private static bool Reset(Type type)
    {
        MethodInfo reset = type.GetMethod("ResetSession", BindingFlags.Public | BindingFlags.Static,
            null, Type.EmptyTypes, null);
        if (reset == null) return false;
        reset.Invoke(null, null);
        return true;
    }

    private static void NoiseAndSecurity(Action<string, bool, string> check)
    {
        NoiseSection noise = new NoiseSection();
        NoiseHeat.Arm(noise);
        NoiseHeat.AddNoise(false);
        NoiseHeat.Tick(9000f, 0f);
        bool resetNoise = Reset(typeof(NoisePatches));
        bool clearedNoise = NoiseHeat.Heat == 0f && NoiseHeat.Shots == 0
            && NoiseHeat.AggroMultiplier == 1f && NoiseHeat.Armed
            && object.ReferenceEquals(NoiseHeat.Settings, noise);
        NoiseHeat.AddNoise(false);
        check("World lifecycle: noise clears between worlds without disabling attacks",
            resetNoise && clearedNoise && NoiseHeat.Shots == 1
            && Math.Abs(NoiseHeat.Heat - noise.NoisePerShot) < 0.001f,
            "reset=" + resetNoise + " cleared=" + clearedNoise + " heat=" + NoiseHeat.Heat);
        NoiseHeat.Disarm();

        SecuritySection security = new SecuritySection();
        SecurityControl.Reset();
        SecurityControl.OnLairCleared(security);
        SecurityControl.DecayToDay(100, security);
        bool resetSecurity = Reset(typeof(SecurityPatches));
        bool clearedSecurity = SecurityControl.Security == 0f && SecurityControl.LairsCleared == 0;
        SecurityControl.SeedFromCleared(2, security);
        SecurityControl.DecayToDay(1, security);
        SecurityControl.DecayToDay(2, security);
        check("World lifecycle: security is reseeded and decays on the new map",
            resetSecurity && clearedSecurity
            && Math.Abs(SecurityControl.Security - (2f * security.PerLairCleared - security.DecayPerDay)) < 0.001f,
            "reset=" + resetSecurity + " cleared=" + clearedSecurity
            + " rating=" + SecurityControl.Security);
        SecurityControl.Reset();
    }

    private static void ColonyEvents(Action<string, bool, string> check)
    {
        EventSection settings = new EventSection { MinDaysBetweenEvents = 2, MaxDaysBetweenEvents = 2,
            SupplyDropWeight = 0f, HerdSurgeWeight = 0f, OutbreakWeight = 0f,
            ReprieveWeight = 0f, ColdSnapWeight = 1f };
        ColonyEventDirector.Arm(settings, 100);
        ColonyEventType cold = ColonyEventDirector.OnHour(102, settings.EventHour, 90000f, 0f, 0f);
        bool reset = Reset(typeof(ColonyEventPatches));
        bool cleared = cold == ColonyEventType.ColdSnap && !ColonyEventDirector.ColdActive(100f)
            && ColonyEventDirector.ColdEfficiencyFactor(100f) == 1f
            && ColonyEventDirector.ColdConsumptionFactor(100f) == 1f
            && ColonyEventDirector.TotalEvents == 0 && ColonyEventDirector.NextEventDay == 0
            && ColonyEventDirector.Armed && object.ReferenceEquals(ColonyEventDirector.Settings, settings);
        ColonyEventType first = ColonyEventDirector.OnHour(1000, settings.EventHour, 100000f, 0f, 0f);
        check("World lifecycle: old cold snap is removed and events schedule from the new world day",
            reset && cleared && first == ColonyEventType.None && ColonyEventDirector.NextEventDay == 1002,
            "reset=" + reset + " cleared=" + cleared + " first=" + first
            + " next=" + ColonyEventDirector.NextEventDay);
        Reset(typeof(ColonyEventPatches));
        ColonyEventDirector.OnHour(1, settings.EventHour, 100f, 0f, 0f);
        check("World lifecycle: new game events do not wait for the old save date",
            reset && ColonyEventDirector.NextEventDay == 3,
            "next=" + ColonyEventDirector.NextEventDay);
        ColonyEventDirector.Disarm();
    }

    private static void NightEffects(Action<string, bool, string> check)
    {
        DecisionPanel.Reset();
        DisturbanceSection settings = new DisturbanceSection { MinDaysBetween = 2, MaxDaysBetween = 2 };
        DisturbanceDeck.Arm(settings, 100);
        DisturbanceDeck.MarkTimed(NightEffectKind.SlowWork, 90000f, 12f);
        DisturbanceDeck.MarkTimed(NightEffectKind.MoreFood, 90000f, 12f);
        DisturbanceDeck.MarkTimed(NightEffectKind.BiggerHorde, 90000f, 12f);
        int expired = 0;
        DecisionPanel.Push(new Decision { Id = "night_old", OnExpire = delegate { expired++; } });
        DecisionPanel.Push(new Decision { Id = "update_notice" });
        bool reset = Reset(typeof(DisturbancePatches));
        bool cleared = DisturbanceDeck.EfficiencyFactor(100f) == 1f
            && DisturbanceDeck.ConsumptionFactor(100f) == 1f
            && DisturbanceDeck.NextCardDay == 0 && DisturbanceDeck.TotalCards == 0
            && DecisionPanel.Pending == 1 && expired == 0
            && DisturbanceDeck.Armed && object.ReferenceEquals(DisturbanceDeck.Settings, settings);
        NightCardSpec first = DisturbanceDeck.OnHour(1000, settings.TriggerHour, 100000f, 0f, 0f);
        check("World lifecycle: night penalties and stale decisions clear while update notice remains",
            reset && cleared && first == null && DisturbanceDeck.NextCardDay == 1002,
            "reset=" + reset + " cleared=" + cleared
            + " queued=" + DecisionPanel.Pending + " next=" + DisturbanceDeck.NextCardDay);
        DisturbanceDeck.Disarm();
        DecisionPanel.Reset();
    }

    private static void Contracts(Action<string, bool, string> check)
    {
        DecisionPanel.Reset();
        ContractBoard.Arm(new ContractSection(), 100);
        ContractBoard.OnDay(101, 100f, 100f, 100f, 0, 90000f);
        bool hadTask = ContractBoard.Active != null;
        int payments = 0;
        ContractBoard.RewardSink = delegate { payments++; return true; };
        DecisionPanel.Push(new Decision { Id = "chore_old" });
        DecisionPanel.Push(new Decision { Id = "privacy_notice" });
        bool reset = Reset(typeof(ContractPatches));
        bool cleared = ContractBoard.Active == null && ContractBoard.Issued == 0
            && ContractBoard.NextIssueDay == 0 && ContractBoard.Armed
            && ContractBoard.RewardSink != null && DecisionPanel.Pending == 1;
        bool issuedImmediately = ContractBoard.OnDay(200, 10000f, 10000f, 10000f, 100, 100000f);
        bool waitsNewDay = !issuedImmediately && ContractBoard.Active == null
            && ContractBoard.NextIssueDay == 201 && payments == 0;
        ContractBoard.OnDay(201, 100f, 100f, 100f, 0, 100100f);
        check("World lifecycle: old chore cannot pay in a new world and first issue follows its day",
            reset && hadTask && cleared && waitsNewDay && ContractBoard.Active != null
            && ContractBoard.Active.IssuedDay == 201,
            "reset=" + reset + " oldTask=" + hadTask + " cleared=" + cleared
            + " waits=" + waitsNewDay + " payments=" + payments);
        ContractBoard.Disarm();
        ContractBoard.RewardSink = null;
        DecisionPanel.Reset();
    }

    private static void Mines(Action<string, bool, string> check)
    {
        MinefieldControl.Reset();
        int payments = 0, explosions = 0;
        MinefieldControl.Consume = delegate { payments++; return true; };
        MinefieldControl.EnemiesInRadius = delegate { return new List<object> { new object() }; };
        MinefieldControl.Detonate = delegate { explosions++; return 1; };
        MinefieldControl.TryPlace(Vector3.zero, 90000f);
        bool reset = Reset(typeof(MinefieldPatches));
        bool cleared = MinefieldControl.Mines.Count == 0 && MinefieldControl.Placed == 0
            && MinefieldControl.Detonations == 0 && MinefieldControl.Kills == 0;
        string error = MinefieldControl.TryPlace(Vector3.zero, 100f);
        int blown = MinefieldControl.Tick(100f + MinefieldControl.ArmSeconds, false);
        check("World lifecycle: old mines clear but placement cost and detonation stay bound",
            reset && cleared && error == null && payments == 2 && blown == 1 && explosions == 1
            && MinefieldControl.Kills == 1,
            "reset=" + reset + " cleared=" + cleared + " payments=" + payments
            + " blown=" + blown + " explosions=" + explosions);
        MinefieldControl.Reset();
    }

    private static void Decoys(Action<string, bool, string> check)
    {
        DecoyControl.Reset();
        DecoySection settings = new DecoySection();
        object oldSquad = new object(), newSquad = new object();
        int payments = 0;
        Func<float, bool> consume = delegate { payments++; return true; };
        DecoyControl.TryStart(oldSquad, settings, 90000f, 100f, consume);
        DecoyControl.OnRedirected();
        bool resetActive = Reset(typeof(DecoyPatches));
        bool cleared = !DecoyControl.Active && DecoyControl.Redirects == 0 && DecoyControl.HoursLeft == 0f;
        DecoyControl.Tick(settings, 100f, true, consume);
        string start = DecoyControl.TryStart(newSquad, settings, 100f, 100f, consume);
        DecoyControl.Stop("test", 100f, settings);
        bool resetCooldown = Reset(typeof(DecoyPatches));
        string restart = DecoyControl.TryStart(newSquad, settings, 1f, 100f, consume);
        check("World lifecycle: decoy target, prepaid ammo and cooldown belong to one world",
            resetActive && resetCooldown && cleared && start == null && restart == null
            && object.ReferenceEquals(DecoyControl.Squad, newSquad) && payments == 3,
            "reset=" + resetActive + " cleared=" + cleared
            + " start=" + start + " restart=" + restart + " payments=" + payments);
        DecoyControl.Reset();
    }

    private static void CombatEffects(Action<string, bool, string> check)
    {
        WoundSystem.Clear();
        Suppression.Clear();
        ReloadPacing.Clear();
        LastStand.Clear();
        object target = new object();
        CombatSection settings = new CombatSection { Bleeding = true, BleedDpsFraction = 0.1f };
        WoundSystem.Add(target, 20f, 100f, settings, 90000f);
        Suppression.Stagger(target, 3);
        ReloadPacing.OnShot(target, 1, 90000f, 3f);
        LastStand.TryUse(target, 90000f, 100f);
        bool reset = Reset(typeof(CombatPatches));
        int damageTicks = 0;
        WoundSystem.Tick(100f, 1f, delegate { damageTicks++; });
        bool oldEffectsGone = damageTicks == 0 && WoundSystem.Count == 0
            && !Suppression.Consume(target) && !ReloadPacing.IsReloading(target, 100f)
            && LastStand.TryUse(target, 100f, 100f);
        bool newWound = WoundSystem.Add(target, 20f, 100f, settings, 100f);
        WoundSystem.Tick(101f, 1f, delegate { damageTicks++; });
        check("World lifecycle: combat effects clear while new wounds still cause damage",
            reset && oldEffectsGone && newWound && damageTicks == 1,
            "reset=" + reset + " oldEffectsGone=" + oldEffectsGone + " ticks=" + damageTicks);
        WoundSystem.Clear();
        Suppression.Clear();
        ReloadPacing.Clear();
        LastStand.Clear();
    }

    private static void EconomyEffects(Action<string, bool, string> check)
    {
        RationingSection rationing = new RationingSection();
        RationingState.Update(0.1f, 200, rationing);
        LogisticsState.RecordHeating(10f, 20f, 1f, false);
        LogisticsState.RecordSpoilage(10f);
        bool resetRations = Reset(typeof(RationingPatches));
        bool resetLogistics = Reset(typeof(LogisticsPatches));
        check("World lifecycle: old rationing and heating do not alter a new colony",
            resetRations && resetLogistics && RationingState.Level == 0
            && RationingState.EfficiencyFactor(rationing) == 1f
            && RationingState.ConsumptionFactor(rationing) == 1f
            && LogisticsState.HeatingCoverage == 0f && LogisticsState.Checks == 0
            && LogisticsState.FuelBurned == 0f && LogisticsState.WoodBurned == 0f
            && LogisticsState.Spoiled == 0f,
            "rationReset=" + resetRations + " logisticsReset=" + resetLogistics
            + " level=" + RationingState.Level + " heat=" + LogisticsState.HeatingCoverage);
        RationingState.Reset();
        LogisticsState.Reset();
    }

    private static void StructureLedger(Action<string, bool, string> check)
    {
        BaseDamageControl.Reset();
        object oldBuilding = new object();
        int repairs = 0;
        BaseDamageControl.Structures = delegate { return new[] { oldBuilding }; };
        BaseDamageControl.IsRepairable = delegate { return true; };
        BaseDamageControl.HealthRatio = delegate { return 0.5f; };
        BaseDamageControl.Repair = delegate { repairs++; };
        BaseDamageControl.Scan();
        bool reset = Reset(typeof(BaseDamagePatches));
        bool cleared = BaseDamageControl.Damaged.Count == 0 && BaseDamageControl.Scans == 0;
        BaseDamageControl.RepairAll();
        bool didNotRepairOldLedger = repairs == 0;
        BaseDamageControl.Scan();
        BaseDamageControl.RepairAll();
        check("World lifecycle: old structure ledger clears and native repair bindings survive",
            reset && cleared && didNotRepairOldLedger && repairs == 1,
            "reset=" + reset + " cleared=" + cleared + " repairs=" + repairs);
        BaseDamageControl.Reset();
    }

    private static void SceneState(Action<string, bool, string> check)
    {
        GameplaySection settings = new GameplaySection { Enabled = true };
        ThreatDirector.Arm(settings);
        ThreatDirector.Suppress(90000f, 1000f);
        EnvironmentModel.Capture(new object());
        EnvironmentModel.Current.Valid = true;
        EnvironmentModel.Current.Temperature = -20f;
        MoraleBubble.Tick(0, 0.5f);
        bool resetThreat = Reset(typeof(GameplayPatches));
        bool resetWeather = Reset(typeof(WeatherPatches));
        bool resetMorale = Reset(typeof(MoralePatches));
        check("World lifecycle: old weather, morale and horde reprieve do not survive a world change",
            resetThreat && resetWeather && resetMorale && !ThreatDirector.IsSuppressed(100f)
            && ThreatDirector.Armed && object.ReferenceEquals(ThreatDirector.Settings, settings)
            && EnvironmentModel.Controller == null && !EnvironmentModel.Valid
            && MoralePatches.LastLevel == -1 && MoraleBubble.LastText.Length == 0,
            "threatReset=" + resetThreat + " weatherReset=" + resetWeather
            + " moraleReset=" + resetMorale + " weather=" + EnvironmentModel.Valid
            + " suppressed=" + ThreatDirector.IsSuppressed(100f));
        ThreatDirector.Armed = false;
        ThreatDirector.Settings = null;
        ThreatDirector.Reset();
        EnvironmentModel.Reset();
        MoraleBubble.Hide();
    }
}
