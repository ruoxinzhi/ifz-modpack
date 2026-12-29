using System;
using System.Collections;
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
        BackgroundUnitySafetyRegressionTests.Run(check);
        PatchStateReloadRegressionTests.Run(check);
        DecisionRecoveryRegressionTests.Run(check);
        NetworkLatencyRegressionTests.Run(check);
        NetFramePacingRegressionTests.Run(check);
        MultiRoomRegressionTests.Run(check);
        GuestFlowRegressionTests.Run(check);
        UiArtAuditRegressionTests.Run(check);
        NativeDialogOverhaulRegressionTests.Run(check);
        HudVisualRegressionTests.Run(check);
        MultiplayerJourneyRegressionTests.Run(check);
        ConnectionJourneyRegressionTests.Run(check);
        LobbyJourneyRegressionTests.Run(check);
        CombatIndependenceRegressionTests.Run(check);
        ExpeditionNativeRegressionTests.Run(check);
        CoopNativeSaveRegressionTests.Run(check);
        ObjectivePersistenceRegressionTests.Run(check);
        StructureRegistrationRegressionTests.Run(check);
        NativeClockRegressionTests.Run(check);
        PactPersistenceRegressionTests.Run(check);
        PerformanceCadenceRegressionTests.Run(check);
        FogHandshakeRegressionTests.Run(check);
        NativeUpdateTimingRegressionTests.Run(check);
        BuildingBaselineRegressionTests.Run(check);
        PlacementProtocolRegressionTests.Run(check);
        NativeBuildPersistenceRegressionTests.Run(check);
        NativeAdoptPersistenceRegressionTests.Run(check);
        HordePressureRegressionTests.Run(check);
        HordeVisibilityRegressionTests.Run(check);
        WarCaptureRegressionTests.Run(check);
        GameplayPersistenceRegressionTests.Run(check);
        WorldLifecycleRegressionTests.Run(check);
        HeadquartersHomeRegressionTests.Run(check);
        CoopSavePathIsolation(check);
        CoopMissingSidecarClearsState(check);

        check("Audit 10 NPC AI is opt-in by default",
            !new NpcAiSection().Enabled,
            "defaultEnabled=" + new NpcAiSection().Enabled);

        CharacterDividerLifecycle(check);
        DisabledPerformanceRestoresQuality(check);
        PerformanceRestoresOnlyOwnedChanges(check);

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

    private static void CoopSavePathIsolation(Action<string, bool, string> check)
    {
        MethodInfo resolver = typeof(NetCoop).GetMethod("ResolveSaveDirectory",
            BindingFlags.Public | BindingFlags.Static);
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ifz-saves");
        string loaded = null;
        string staleNewGame = null;
        string firstNewSave = null;
        string traversal = null;
        if (resolver != null)
        {
            loaded = resolver.Invoke(null, new object[] { root, "save-A", false, "save-A", false }) as string;
            staleNewGame = resolver.Invoke(null, new object[] { root, "save-A", false, "save-A", true }) as string;
            firstNewSave = resolver.Invoke(null, new object[] { root, "save-B", false, "save-A", true }) as string;
            traversal = resolver.Invoke(null, new object[] { root, "..\\IFZ.ModPack", false, "save-A", false }) as string;
        }
        string expectedA = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "save-A"));
        string expectedB = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "save-B"));
        check("Co-op persistence uses the loaded save directory and never falls back to a stale save or install-wide directory",
            loaded == expectedA && staleNewGame == null && firstNewSave == expectedB && traversal == null,
            "resolver=" + (resolver != null) + " loaded=" + loaded
            + " staleNewGame=" + staleNewGame + " firstNewSave=" + firstNewSave
            + " traversal=" + traversal);
    }

    private static void CoopMissingSidecarClearsState(Action<string, bool, string> check)
    {
        const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "ifz-coop-sidecar-" + Guid.NewGuid().ToString("N"));
        string saveA = System.IO.Path.Combine(root, "save-A");
        string saveB = System.IO.Path.Combine(root, "save-B");
        FieldInfo pursesField = typeof(NetTreasury).GetField("Purses", privateStatic);
        FieldInfo typesResolved = typeof(NetTreasury).GetField("_typesResolved", privateStatic);
        object previousTypesResolved = typesResolved.GetValue(null);
        IDictionary purses = (IDictionary)pursesField.GetValue(null);
        Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
        try
        {
            typesResolved.SetValue(null, false);
            NetCoop.Reset();
            NetPact.Reset(); NetTrade.Reset(); NetEnding.Reset(); NetMilestone.Reset();
            NetBases.Reset(); NetPopulation.Reset();
            purses.Clear();

            object hostSeat = Activator.CreateInstance(seatType, true);
            object nativeController = new object();
            object nativeContainer = new object();
            object nativeVirtual = new object();
            seatType.GetField("Borrowed").SetValue(hostSeat, true);
            seatType.GetField("Native").SetValue(hostSeat, true);
            seatType.GetField("Controller").SetValue(hostSeat, nativeController);
            seatType.GetField("Container").SetValue(hostSeat, nativeContainer);
            seatType.GetField("Virtual").SetValue(hostSeat, nativeVirtual);
            Dictionary<string, float> hostLedger = (Dictionary<string, float>)
                seatType.GetField("Ledger").GetValue(hostSeat);
            hostLedger["res_wood"] = 314f;
            purses["p0"] = hostSeat;

            NetCoop.Enter("p2");
            NetCoop.RegisterSquad(902);
            NetCoop.RegisterNativeJob("save-A-draft", "farmland", 10f, 20f, 6f);
            NetTreasury.Set("res_wood", 271f);
            NetCoop.Exit();
            NetCoop.ImportStructureOwners(new Dictionary<string, string>
                { { "save-A-building", "p2" } });
            NetCoop.RegisterControlledStructure("save-A-controlled", "p2", 10f, 20f, null);
            NetBases.Register("save-A-hq", "p2", 10f, 20f, null);
            NetPopulation.Import(new NetPopulation.SaveData
                { People = new Dictionary<string, string> { { "save-A-person", "p2" } } });
            NetPact.ImportPairs(new List<string> { "p0|p2" });
            NetPact.ImportAlliances(new List<string> { "p0|p2" }, new List<string> { "p2>p0" });
            NetTrade.Import(new List<NetTrade.Convoy>
                { new NetTrade.Convoy { Id = 4, Owner = "p2", Target = "p0" } });
            NetEnding.Import(new NetEnding.Paper { Day = 12, Orders = 7, Score = 30 });
            NetMilestone.Import(2);
            NetCoop.Arm();

            NetCoop.Save(saveA);
            NetCoop.Load(saveA);
            bool restoredA = NetCoop.Owners.Contains("p2")
                && NetCoop.OwnerOfSquad(902) == null && NetCoop.HasPendingJobs
                && NetCoop.StructureOwner("save-A-controlled") == "p2"
                && NetBases.Count == 1
                && NetPopulation.Export().People.ContainsKey("save-A-person")
                && NetPact.ExportAlliances().Count == 1
                && NetTrade.Count == 1 && NetEnding.Current.Day == 12
                && NetMilestone.Export() == 2;

            NetCoop.RegisterControlledStructure("save-A-live-controlled", "p2", 11f, 21f, null);
            NetCoop.Load(saveB);
            bool clearedMissingSave = NetCoop.Owners.Count == 0
                && NetCoop.SquadCount == 0 && !NetCoop.HasPendingJobs
                && NetCoop.StructureOwner("save-A-building") == null
                && NetCoop.StructureOwner("save-A-controlled") == null
                && NetCoop.ControlledStructures.Count == 0
                && NetBases.Count == 0 && NetPopulation.Export().People.Count == 0
                && NetPact.ExportPairs().Count == 0 && NetPact.ExportAlliances().Count == 0
                && NetPact.ExportAllianceOffers().Count == 0 && NetTrade.Count == 0
                && NetEnding.Current.Day == 0 && NetMilestone.Export() == 0
                && !purses.Contains("p2") && NetCoop.Armed;
            object preservedHostSeat = purses["p0"];
            bool hostTreasuryPreserved = ReferenceEquals(hostSeat, preservedHostSeat)
                && ReferenceEquals(nativeController, seatType.GetField("Controller").GetValue(preservedHostSeat))
                && ReferenceEquals(nativeContainer, seatType.GetField("Container").GetValue(preservedHostSeat))
                && ReferenceEquals(nativeVirtual, seatType.GetField("Virtual").GetValue(preservedHostSeat))
                && (bool)seatType.GetField("Borrowed").GetValue(preservedHostSeat)
                && (bool)seatType.GetField("Native").GetValue(preservedHostSeat)
                && hostLedger["res_wood"] == 314f;

            NetCoop.Load(saveA);
            NetCoop.Load(null);
            bool emptyPathCleared = NetCoop.Owners.Count == 0
                && NetCoop.SquadCount == 0 && NetBases.Count == 0
                && NetPopulation.Export().People.Count == 0
                && NetPact.ExportPairs().Count == 0 && NetTrade.Count == 0
                && !purses.Contains("p2");

            NetCoop.Load(saveA);
            System.IO.Directory.CreateDirectory(saveB);
            System.IO.File.WriteAllText(System.IO.Path.Combine(saveB, "coop.json"), "{broken-json");
            NetCoop.Load(saveB);
            bool unreadableSidecarCleared = NetCoop.Owners.Count == 0
                && NetCoop.SquadCount == 0 && NetBases.Count == 0
                && NetPopulation.Export().People.Count == 0 && NetTrade.Count == 0
                && !purses.Contains("p2") && ReferenceEquals(hostSeat, purses["p0"]);
            check("Co-op persistence: loading a save without a sidecar clears prior room state and preserves the host-owned treasury",
                restoredA && clearedMissingSave && hostTreasuryPreserved
                    && emptyPathCleared && unreadableSidecarCleared,
                "restoredA=" + restoredA + " clearedMissing=" + clearedMissingSave
                + " hostTreasuryPreserved=" + hostTreasuryPreserved
                + " emptyPathCleared=" + emptyPathCleared
                + " unreadableSidecarCleared=" + unreadableSidecarCleared);
        }
        finally
        {
            NetCoop.Reset(); NetPact.Reset(); NetTrade.Reset(); NetEnding.Reset();
            NetMilestone.Reset(); NetBases.Reset(); NetPopulation.Reset();
            purses.Clear();
            typesResolved.SetValue(null, previousTypesResolved);
            if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, true);
        }
    }

    private static void CharacterDividerLifecycle(Action<string, bool, string> check)
    {
        const int vanillaDivider = 15;
        Type characterType = typeof(Gameplay.Units.Characters.Character);
        UnityEngine.Object[] oldCharacters;
        bool hadRegistry = UnityEngine.Object.Registry.TryGetValue(characterType, out oldCharacters);
        int oldDivider = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames;
        try
        {
            PerformanceEngine.Restore();
            Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames = vanillaDivider;
            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[0];
            PerformanceEngine.Apply(new PerformanceSection
            { Enabled = true, LegacyTuning = true, CharacterUpdateDivider = 30, TargetFrameRate = 0 }, false);
            bool appliedBeforeCharacters = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == 30;

            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[]
                { new UnityEngine.Object() };
            PerformanceEngine.Apply(new PerformanceSection
            { Enabled = true, LegacyTuning = true, CharacterUpdateDivider = 12, TargetFrameRate = 0 }, false);
            bool reloadPreservedSlots = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == 30;

            PerformanceEngine.Restore();
            bool restorePreservedSlots = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == 30;
            int scansBeforeDisabledTicks = UnityEngine.Object.FindObjectsOfTypeCalls;
            UnityEngine.Time.unscaledTime = 1f;
            PerformanceEngine.Tick(new PerformanceSection { Enabled = false });
            UnityEngine.Time.unscaledTime = 1.1f;
            PerformanceEngine.Tick(new PerformanceSection { Enabled = false });
            bool disabledTicksAreThrottled = UnityEngine.Object.FindObjectsOfTypeCalls
                - scansBeforeDisabledTicks <= 1;

            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[0];
            UnityEngine.Time.unscaledTime = 10f;
            PerformanceEngine.Tick(new PerformanceSection { Enabled = false });
            bool restoredAfterCharactersGone = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == vanillaDivider;

            var live = new PerformanceSection { LegacyTuning = true, CharacterUpdateDivider = 30 };
            PerformanceEngine.Apply(live, false);
            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[] { new UnityEngine.Object() };
            live.CharacterUpdateDivider = 0;
            PerformanceEngine.Apply(live, false);
            bool slotsIntact = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == 30;
            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[0];
            UnityEngine.Time.unscaledTime = 20f;
            PerformanceEngine.Tick(live);
            check("Zero divider releases only the slot override once all characters are gone",
                slotsIntact && Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == vanillaDivider,
                "divider=" + Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames);

            var retarget = new PerformanceSection { LegacyTuning = true, CharacterUpdateDivider = 30 };
            PerformanceEngine.Apply(retarget, false);
            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[] { new UnityEngine.Object() };
            retarget.CharacterUpdateDivider = 12;
            PerformanceEngine.Apply(retarget, false);
            bool retargetWaited = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == 30;
            UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[0];
            UnityEngine.Time.unscaledTime = 30f;
            PerformanceEngine.Tick(retarget);
            check("Positive divider reload is applied once occupied character slots release",
                retargetWaited && Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames == 12,
                "waited=" + retargetWaited + " divider=" + Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames);

            check("性能：只在角色创建前设置分片，存活期间不改槽位且停用扫描限频",
                appliedBeforeCharacters && reloadPreservedSlots && restorePreservedSlots
                    && disabledTicksAreThrottled && restoredAfterCharactersGone,
                "before=" + appliedBeforeCharacters + " reload=" + reloadPreservedSlots
                + " restoreWhileAlive=" + restorePreservedSlots
                + " throttled=" + disabledTicksAreThrottled
                + " restoreAfterDespawn=" + restoredAfterCharactersGone);
        }
        finally
        {
            UnityEngine.Object.Registry.Remove(characterType);
            if (hadRegistry) UnityEngine.Object.Registry[characterType] = oldCharacters;
            Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames = oldDivider;
            PerformanceEngine.Restore();
        }
    }

    private static void DisabledPerformanceRestoresQuality(Action<string, bool, string> check)
    {
        int oldFrameRate = UnityEngine.Application.targetFrameRate;
        int oldVSync = UnityEngine.QualitySettings.vSyncCount;
        float oldLodBias = UnityEngine.QualitySettings.lodBias;
        try
        {
            PerformanceEngine.Restore();
            UnityEngine.Application.targetFrameRate = 53;
            UnityEngine.QualitySettings.vSyncCount = 2;
            UnityEngine.QualitySettings.lodBias = 1.4f;
            PerformanceEngine.Apply(new PerformanceSection
            { Enabled = true, LegacyTuning = true, UseGameFpsHandler = false, TargetFrameRate = 24,
              VSyncCount = 0, LodBias = 0.5f, CharacterUpdateDivider = 0 }, false);
            bool optimized = UnityEngine.Application.targetFrameRate == 24
                && UnityEngine.QualitySettings.vSyncCount == 0
                && UnityEngine.QualitySettings.lodBias == 0.5f;

            PerformanceEngine.Apply(new PerformanceSection
            { LegacyTuning = true, TargetFrameRate = 0, VSyncCount = 0, LodBias = 0.5f, CharacterUpdateDivider = 0 }, false);
            check("Clearing a temporary FPS cap on reload keeps other tuning active",
                UnityEngine.Application.targetFrameRate == 53 && UnityEngine.QualitySettings.vSyncCount == 0
                && UnityEngine.QualitySettings.lodBias == 0.5f, "fps=" + UnityEngine.Application.targetFrameRate);

            PerformanceEngine.Tick(new PerformanceSection { Enabled = false });
            bool restored = UnityEngine.Application.targetFrameRate == 53
                && UnityEngine.QualitySettings.vSyncCount == 2
                && Math.Abs(UnityEngine.QualitySettings.lodBias - 1.4f) < 0.001f;
            check("performance layer disable restores its captured frame-rate and quality settings",
                optimized && restored,
                "optimized=" + optimized + " restored=" + restored
                + " fps=" + UnityEngine.Application.targetFrameRate
                + " vsync=" + UnityEngine.QualitySettings.vSyncCount
                + " lod=" + UnityEngine.QualitySettings.lodBias);
        }
        finally
        {
            PerformanceEngine.Restore();
            UnityEngine.Application.targetFrameRate = oldFrameRate;
            UnityEngine.QualitySettings.vSyncCount = oldVSync;
            UnityEngine.QualitySettings.lodBias = oldLodBias;
        }
    }

    private static void PerformanceRestoresOnlyOwnedChanges(Action<string, bool, string> check)
    {
        Type type = typeof(VolumetricFogAndMist.VolumetricFog);
        UnityEngine.Object[] oldComponents;
        bool hadRegistry = UnityEngine.Object.Registry.TryGetValue(type, out oldComponents);
        bool hadFps = PlayerPrefs.HasKey("FrameRateTarget");
        int oldFps = PlayerPrefs.GetInt("FrameRateTarget");
        try
        {
            PerformanceEngine.Restore();
            PlayerPrefs.DeleteKey("FrameRateTarget");
            var alreadyOff = new VolumetricFogAndMist.VolumetricFog { enabled = false };
            var turnedOff = new VolumetricFogAndMist.VolumetricFog { enabled = true };
            UnityEngine.Object.Registry[type] = new UnityEngine.Object[] { alreadyOff, turnedOff };
            PerformanceEngine.Apply(new PerformanceSection
            {
                Enabled = true, LegacyTuning = true, UseGameFpsHandler = false, TargetFrameRate = 24,
                CharacterUpdateDivider = 0, DisableHeavyPostProcessing = true,
                DisableComponents = new List<string> { type.FullName }
            }, false);
            bool disabled = !alreadyOff.enabled && !turnedOff.enabled;
            PerformanceEngine.Restore();
            check("性能恢复：保持游戏原先关闭的特效，只重新开启Mod关掉的对象",
                disabled && !alreadyOff.enabled && turnedOff.enabled,
                "originallyOff=" + alreadyOff.enabled + " originallyOn=" + turnedOff.enabled);
            check("性能恢复：原先未保存帧率上限时恢复游戏默认设置",
                !PlayerPrefs.HasKey("FrameRateTarget"),
                "hasPreference=" + PlayerPrefs.HasKey("FrameRateTarget"));

            var section = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true, TargetFrameRate = 0, CharacterUpdateDivider = 0,
                DisableHeavyPostProcessing = true, HeavyComponentRescanSeconds = 1,
                DisableComponents = new List<string> { type.FullName }
            };
            PerformanceEngine.Apply(section, false);
            section.DisableHeavyPostProcessing = false;
            PerformanceEngine.Apply(section, false);
            check("性能恢复：单独取消重特效优化立即恢复画面组件",
                turnedOff.enabled && !alreadyOff.enabled,
                "originallyOff=" + alreadyOff.enabled + " originallyOn=" + turnedOff.enabled);
            PerformanceEngine.Restore();

            section.DisableHeavyPostProcessing = true;
            UnityEngine.Time.time = 100f;
            PerformanceEngine.Apply(section, false);
            PerformanceEngine.Restore();
            var runner = new ModPackRunner();
            typeof(ModPackRunner).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(runner, new ModPackConfig { Enabled = false, Performance = section });
            UnityEngine.Time.time = 200f;
            typeof(ModPackRunner).GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(runner, null);
            check("性能恢复：总开关关闭后每帧驱动不会重新关闭原生特效",
                turnedOff.enabled && !alreadyOff.enabled,
                "originallyOff=" + alreadyOff.enabled + " originallyOn=" + turnedOff.enabled);
        }
        finally
        {
            PerformanceEngine.Restore();
            if (hadRegistry) UnityEngine.Object.Registry[type] = oldComponents;
            else UnityEngine.Object.Registry.Remove(type);
            if (hadFps) PlayerPrefs.SetInt("FrameRateTarget", oldFps);
            else PlayerPrefs.DeleteKey("FrameRateTarget");
        }
    }
}
