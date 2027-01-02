using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditAdoptionLifecycleRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    internal static void Run(Action<string, bool, string> check)
    {
        foreach (float target in new[] { 0.4f, 0.6f, 0.62f })
        {
            float selected = target;
            Case(check, "Partial authority: extension target " + selected + " cannot shrink or bypass the native minimum difference", delegate(Fixture f)
            {
                f.Building.Done = f.Building.Claimed = true;
                f.Building.PartialBuildingHandler.CurrentPartialValue = 0.6f;
                f.Building.PartialBuildingHandler.TargetValue = 0.6f;
                NetCoop.BindStructure(f.Building, "p2");
                string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, selected, true);
                return error != null && f.Building.StartCalls == 0 && NetAdopt.ClaimCount == 0
                    && f.Building.PartialBuildingHandler.TargetValue == 0.6f && f.Building.Done
                    && NetCoop.OwnerOfStructure(f.Building) == "p2";
            });
        }
        Case(check, "Partial authority: a valid final extension reaches exactly the native full-building target", delegate(Fixture f)
        {
            f.Building.Done = f.Building.Claimed = true;
            f.Building.PartialBuildingHandler.CurrentPartialValue = 0.4f;
            NetCoop.BindStructure(f.Building, "p2");
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, 1f, true);
            return error == null && f.Building.StartCalls == 1 && NetAdopt.ClaimCount == 1
                && f.Building.PartialBuildingHandler.TargetValue == 1f;
        });
        Case(check, "Partial authority: a native-valid small share is preserved instead of charging for an invented five percent", delegate(Fixture f)
        {
            f.Building.SetVolume(10000f);
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, 0.02f, false);
            return error == null && f.Building.StartCalls == 1 && NetAdopt.ClaimCount == 1
                && f.Building.PartialBuildingHandler.TargetValue == 0.02f;
        });
        Case(check, "Partial authority: a forged share below the native minimum volume never creates work", delegate(Fixture f)
        {
            f.Adapter._adaptConfig.MinVolumeForPartialAdapt = 10;
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, 0.1f, false);
            return error != null && f.Building.StartCalls == 0 && NetAdopt.ClaimCount == 0
                && NetCoop.OwnerOfStructure(f.Building) == null && ReferenceEquals(f.Building.Purse, f.OriginalRooms);
        });
        Case(check, "Partial authority: the exact native minimum ratio survives float multiplication rounding", delegate(Fixture f)
        {
            f.Adapter._adaptConfig.MinVolumeForPartialAdapt = 29; f.Building.SetVolume(103f);
            float nativeRatio = 29f / 103f;
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, nativeRatio, false);
            return error == null && f.Building.StartCalls == 1
                && f.Building.PartialBuildingHandler.TargetValue == nativeRatio;
        });
        Case(check, "Partial authority: missing native extension limits refuse before changing the completed building", delegate(Fixture f)
        {
            f.Adapter._adaptConfig = null;
            f.Building.Done = f.Building.Claimed = true;
            f.Building.PartialBuildingHandler.CurrentPartialValue = 0.4f;
            f.Building.PartialBuildingHandler.TargetValue = 0.4f;
            NetCoop.BindStructure(f.Building, "p2");
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, 0.8f, true);
            return error != null && f.Building.StartCalls == 0 && NetAdopt.ClaimCount == 0
                && f.Building.PartialBuildingHandler.TargetValue == 0.4f;
        });
        Case(check, "Partial authority: an extension cannot publish a blueprint different from the building it actually expands", delegate(Fixture f)
        {
            f.Building.Done = f.Building.Claimed = true; f.Building.Draft.Id = "hospital";
            f.Building.PartialBuildingHandler.CurrentPartialValue = 0.4f;
            NetCoop.BindStructure(f.Building, "p2");
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, 0.8f, true);
            return error != null && f.Building.StartCalls == 0 && NetAdopt.ClaimCount == 0
                && f.Building.Draft.Id == "hospital";
        });
        Case(check, "Adoption lifecycle: a full-adapt refusal restores the city building's owner and native purse", delegate(Fixture f)
        {
            f.Building.ThrowBeforeStart = true;
            int handle; string error = NetAdopt.Start("factory", 12f, 30f, out handle);
            return error != null && handle == 0 && NetAdopt.ClaimCount == 0
                && NetCoop.OwnerOfStructure(f.Building) == null
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms)
                && ReferenceEquals(f.Building.StateMachine.State.Purse, f.OriginalRooms);
        });
        Case(check, "Adoption lifecycle: a missing partial material is rejected before claiming or rebinding", delegate(Fixture f)
        {
            f.Building.BuildingMaterialChanger = null;
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", false, 0.6f, false);
            return error != null && NetAdopt.ClaimCount == 0 && f.Building.StartCalls == 0
                && NetCoop.OwnerOfStructure(f.Building) == null
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms);
        });
        Case(check, "Adoption lifecycle: a native no-op cannot become a successful empty claim", delegate(Fixture f)
        {
            f.Building.NoopStart = true;
            int handle; string error = NetAdopt.Start("factory", 12f, 30f, out handle);
            List<BuildingOp> completed = NetAdopt.Tick(0f);
            return error != null && handle == 0 && NetAdopt.ClaimCount == 0 && completed.Count == 0
                && !f.Building.IsClaimedByPlayer && NetCoop.OwnerOfStructure(f.Building) == null;
        });
        Case(check, "Adoption lifecycle: unavailable extra-adapt entry cannot alter the existing target geometry", delegate(Fixture f)
        {
            f.Building.Done = f.Building.Claimed = true;
            f.Building.PartialBuildingHandler.TargetValue = 0.6f;
            NetCoop.BindStructure(f.Building, "p2");
            f.Set(typeof(NetAdopt), "_startExtraAdapt", null);
            string error = NetAdopt.StartPartial(f.Building.Id, "factory", true, 0.8f, true);
            return error != null && NetAdopt.ClaimCount == 0 && f.Building.StartCalls == 0
                && f.Building.PartialBuildingHandler.TargetValue == 0.6f
                && f.Building.BuildingMaterialChanger.Style == AdaptationStyle.Vertical
                && NetCoop.OwnerOfStructure(f.Building) == "p2";
        });
        Case(check, "Adoption lifecycle: a transient native status failure retains the real claim for recovery", delegate(Fixture f)
        {
            f.Start(false); f.Building.ThrowDoneOnce = true;
            bool held = NetAdopt.Tick(0f).Count == 0 && NetAdopt.ClaimCount == 1;
            f.Building.Done = true; f.Building.BuildWork.Done = true;
            List<BuildingOp> completed = NetAdopt.Tick(0f);
            return held && NetAdopt.ClaimCount == 0 && completed.Count == 1
                && completed[0].Key == f.Building.Id && f.Building.StartCalls == 1;
        });
        Case(check, "Adoption lifecycle: a cancelled full conversion retires without claiming the abandoned city building", delegate(Fixture f)
        {
            f.Start(false); f.Building.Constructing = false; f.Building.StateMachine.CurrentState.StateType = "Abandoned";
            List<BuildingOp> completed = NetAdopt.Tick(0f);
            return completed.Count == 0 && NetAdopt.ClaimCount == 0
                && !f.Building.Claimed && NetCoop.OwnerOfStructure(f.Building) == null;
        });
        Case(check, "Adoption lifecycle: cancelled extension keeps existing ownership without publishing a false completion", delegate(Fixture f)
        {
            f.Start(true); f.Building.Extra = false; f.Building.Done = true;
            f.Building.StateMachine.CurrentState.StateType = "Completed";
            List<BuildingOp> completed = NetAdopt.Tick(0f);
            return completed.Count == 0 && NetAdopt.ClaimCount == 0
                && f.Building.Claimed && NetCoop.OwnerOfStructure(f.Building) == "p2";
        });
        Case(check, "Adoption lifecycle: destroyed native targets release the pending claim instead of being ticked indefinitely", delegate(Fixture f)
        {
            f.Start(false); UnityEngine.Object.Destroy(f.Building);
            return NetAdopt.Tick(0f).Count == 0 && NetAdopt.ClaimCount == 0;
        });
        Case(check, "HQ claim lifecycle: a missing headquarters blueprint leaves the city purse untouched", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); HeadquartersData.Instance.Missing = true;
            string error = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return error != null && !f.Building.IsHq && f.Building.Adaptations == 0
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms)
                && NetCoop.OwnerOfStructure(f.Building) == null && NetBases.Of("p2") == null;
        });
        Case(check, "HQ claim lifecycle: unavailable population ownership refuses before converting the picked building", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); f.Set(typeof(NetPopulation), "Active", (Func<bool>)(() => true));
            f.Set(typeof(NetPopulation), "GuestMode", (Func<bool>)(() => false));
            string error = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return error != null && !f.Building.IsHq && f.Building.Adaptations == 0
                && !f.Building.Claimed && NetCoop.OwnerOfStructure(f.Building) == null
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms) && NetBases.Of("p2") == null;
        });
        Case(check, "Adoption recovery: a native rollback failure remains a tracked recovery job and retries without claiming success", delegate(Fixture f)
        {
            f.Building.ThrowDuringEnter = true; f.Building.StateMachine.ThrowRestoreOnce = true;
            int handle; string error = NetAdopt.Start("factory", 12f, 30f, out handle);
            bool retained = error != null && handle == 0 && NetAdopt.ClaimCount == 1 && NetAdopt.ExportClaims().Count == 1;
            List<BuildingOp> completed = NetAdopt.Tick(0f);
            return retained && completed.Count == 0 && NetAdopt.ClaimCount == 0
                && !f.Building.Constructing && f.Building.StateMachine.CurrentState.StateType == "Abandoned"
                && NetCoop.OwnerOfStructure(f.Building) == null && ReferenceEquals(f.Building.Purse, f.OriginalRooms);
        });
        Case(check, "Adoption recovery: a saved failed rollback resumes restoration instead of resuming broken construction", delegate(Fixture f)
        {
            f.Building.ThrowDuringEnter = true; f.Building.StateMachine.ThrowRestoreOnce = true;
            int handle; string error = NetAdopt.Start("factory", 12f, 30f, out handle);
            List<NetAdopt.SaveData> pending = Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetAdopt.SaveData>>(
                Newtonsoft.Json.JsonConvert.SerializeObject(NetAdopt.ExportClaims()));
            bool saved = error != null && pending.Count == 1;
            NetAdopt.Reset(); NetAdopt.ImportClaims(pending);
            f.Set(typeof(ZenjectExtensions.Installers.GameInitializer), "IsGameStarted", true);
            f.Set(typeof(Ifz.SaveHandler), "LoadingData", false);
            f.Set(typeof(GameBridge), "_stockrooms", f.OriginalRooms);
            List<BuildingOp> completed = NetAdopt.Tick(0f);
            return saved && completed.Count == 0 && NetAdopt.ClaimCount == 0 && NetAdopt.ExportClaims().Count == 0
                && !f.Building.Constructing && NetCoop.OwnerOfStructure(f.Building) == null
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms);
        });
        Case(check, "Adoption recovery: a native tail callback failure keeps its already-created real work", delegate(Fixture f)
        {
            f.Building.ThrowAfterStart = true;
            int handle; string error = NetAdopt.Start("factory", 12f, 30f, out handle);
            return error == null && handle != 0 && NetAdopt.ClaimCount == 1 && f.Building.BuildWork != null
                && f.Building.IsConstructing && NetCoop.OwnerOfStructure(f.Building) == "p2";
        });
        Case(check, "Population recovery: retry repairs the already-created resident whose housing setter failed", delegate(Fixture f)
        {
            var citizens = new SeedRegistry(); var workers = new SeedWorkers(citizens);
            NetCoop.BindStructure(f.Building, "p2");
            string first = NetPopulation.Seed("p2", f.Building, workers, citizens, 2, 0);
            string second = NetPopulation.Seed("p2", f.Building, workers, citizens, 2, 0);
            return first != null && second == null && citizens.Citizens.Count == 2
                && ReferenceEquals(citizens.Citizens[0].HouseData.House, f.Building)
                && ReferenceEquals(citizens.Citizens[1].HouseData.House, f.Building);
        });
        Case(check, "Population recovery: save and load preserve the pending resident repair without granting more people", delegate(Fixture f)
        {
            var citizens = new SeedRegistry(); var workers = new SeedWorkers(citizens);
            NetCoop.BindStructure(f.Building, "p2");
            string first = NetPopulation.Seed("p2", f.Building, workers, citizens, 2, 0);
            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<NetPopulation.SaveData>(
                Newtonsoft.Json.JsonConvert.SerializeObject(NetPopulation.Export()));
            NetPopulation.Reset(); NetPopulation.Import(data);
            string resumed = NetPopulation.Seed("p2", f.Building, workers, citizens, 2, 0);
            return first != null && resumed == null && citizens.Citizens.Count == 2
                && ReferenceEquals(citizens.Citizens[0].HouseData.House, f.Building)
                && ReferenceEquals(citizens.Citizens[1].HouseData.House, f.Building);
        });
        Case(check, "Population setup: native trait policy replaces the raw opening adult and child counts", delegate(Fixture f)
        {
            var workers = new InitialPopulationWorkers();
            MethodInfo policy = typeof(NetPopulation).GetMethod("InitialPopulationCounts", Static);
            object[] invocation = { workers, 12, 4, 0, 0 };
            if (policy == null) return false;
            policy.Invoke(null, invocation);
            return (int)invocation[3] == 1 && (int)invocation[4] == 0;
        });
        Case(check, "Population setup: only the first current opening squad receives the militaristic trait flag", delegate(Fixture f)
        {
            var creator = new TraitAwareSquadsCreator();
            MethodInfo create = typeof(NetPopulation).GetMethod("SpawnOpeningSquads", Static);
            object seed = Activator.CreateInstance(typeof(NetPopulation).GetNestedType("SeedState"));
            if (create == null) return false;
            object error = create.Invoke(null, new object[] { creator, f.Building, 3, seed, "p2" });
            return error == null && creator.Flags.Count == 3
                && creator.Flags[0] && !creator.Flags[1] && !creator.Flags[2];
        });
        Case(check, "HQ recovery: a population-stage refusal cannot leave two unregistered native headquarters", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); f.Set(typeof(NetPopulation), "Active", (Func<bool>)(() => true));
            f.Set(typeof(NetPopulation), "GuestMode", (Func<bool>)(() => false));
            f.Set(typeof(NetPopulation), "<Bound>k__BackingField", true);
            string first = NetBasesPatches.Claim(f.Building, "p2", 1f);
            var other = new NativeBuilding { Id = "second-pending-headquarters", Purse = f.OriginalRooms };
            other.StateMachine.State.Purse = f.OriginalRooms;
            f.AddBuilding(other);
            string second = NetBasesPatches.Claim(other, "p2", 1f);
            return first != null && second != null && other.Adaptations == 0;
        });
        Case(check, "HQ recovery: a saved partially initialized headquarters reserves the same building for retry", delegate(Fixture f)
        {
            f.ConfigureHeadquarters();
            f.Building.AdaptImmediately(new NativeDraft { Id = "bld_hq" }, AdaptationStyle.Vertical, 1f);
            NetCoop.BindStructure(f.Building, "p2");
            var ownership = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(
                Newtonsoft.Json.JsonConvert.SerializeObject(NetCoop.ExportStructureOwners()));
            NetCoop.ImportStructureOwners(ownership);
            var other = new NativeBuilding { Id = "replacement-pending-headquarters", Purse = f.OriginalRooms };
            other.StateMachine.State.Purse = f.OriginalRooms; f.AddBuilding(other);
            f.Set(typeof(NetPopulation), "Active", null);
            string error = NetBasesPatches.Claim(other, "p2", 1f);
            return error != null && other.Adaptations == 0 && NetBases.Of("p2") == null
                && NetCoop.OwnerOfStructure(f.Building) == "p2";
        });
        Case(check, "HQ recovery: retrying the same native headquarters completes registration without adapting twice", delegate(Fixture f)
        {
            f.ConfigureHeadquarters();
            f.Building.AdaptImmediately(new NativeDraft { Id = "bld_hq" }, AdaptationStyle.Vertical, 1f);
            NetCoop.BindStructure(f.Building, "p2"); f.Set(typeof(NetPopulation), "Active", null);
            string error = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return error == null && f.Building.Adaptations == 1 && NetBases.Of("p2") != null
                && NetBases.Of("p2").Key == f.Building.Id;
        });
        Case(check, "Adoption recovery: automatic native rollback retries stop at ten and the visible action resumes the same saved job", delegate(Fixture f)
        {
            float previous = UnityEngine.Time.unscaledTime;
            try
            {
                f.Building.ThrowDuringEnter = true; f.Building.StateMachine.RestoreFailures = 100;
                int handle; NetAdopt.Start("factory", 12f, 30f, out handle);
                for (int i = 0; i < 10; i++) { UnityEngine.Time.unscaledTime += 2f; NetAdopt.Tick(0f); }
                int attempts = f.Building.StateMachine.RestoreCalls;
                for (int i = 0; i < 20; i++) { UnityEngine.Time.unscaledTime += 2f; NetAdopt.Tick(0f); }
                Action retry = null;
                foreach (var action in RecoveryTaskRegistry.Snapshot())
                    if (action.Label == "重试建筑恢复") retry = action.Handler;
                bool held = attempts == 11 && f.Building.StateMachine.RestoreCalls == attempts
                    && retry != null && NetAdopt.ExportClaims().Count == 1;
                f.Building.StateMachine.RestoreFailures = 0;
                if (retry != null) retry();
                NetAdopt.Tick(0f);
                bool removed = true;
                foreach (var action in RecoveryTaskRegistry.Snapshot())
                    if (action.Label == "重试建筑恢复") removed = false;
                return held && removed && NetAdopt.ClaimCount == 0 && NetCoop.OwnerOfStructure(f.Building) == null;
            }
            finally { UnityEngine.Time.unscaledTime = previous; }
        });
        Case(check, "Adoption recovery: a pending rollback cannot be reused as a successful new adaptation", delegate(Fixture f)
        {
            f.Building.ThrowDuringEnter = true; f.Building.StateMachine.ThrowRestoreOnce = true;
            int handle; NetAdopt.Start("factory", 12f, 30f, out handle);
            f.Building.ThrowDuringEnter = false;
            f.Building.Constructing = false; f.Building.StateMachine.State.StateType = "Abandoned";
            string second = NetAdopt.Start("factory", 12f, 30f, out handle);
            return second != null && handle == 0 && f.Building.StartCalls == 1 && NetAdopt.ClaimCount == 1;
        });
        Case(check, "Adoption bindings: an incomplete cached partial spine never reports itself ready", delegate(Fixture f)
        {
            f.Set(typeof(NetAdopt), "_setTarget", null);
            return !NetAdopt.PartialReady && !NetAdopt.PartialReady;
        });
        Case(check, "Population initialization: a child attributed by the native AddCitizen hook still receives its own headquarters", delegate(Fixture f)
        {
            var citizens = new SeedRegistry { BindDuringCreation = true }; var workers = new SeedWorkers(citizens);
            NetCoop.BindStructure(f.Building, "p2"); f.Set(typeof(NetPopulation), "Active", (Func<bool>)(() => true));
            string error = NetPopulation.Seed("p2", f.Building, workers, citizens, 0, 1);
            return error == null && citizens.Citizens.Count == 1 && citizens.Citizens[0].IsChild
                && ReferenceEquals(citizens.Citizens[0].HouseData.House, f.Building);
        });
        Case(check, "HQ recovery: native conversion interrupted after changing the draft restores the original city building", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); f.Building.ThrowHqBeforeComplete = true;
            string error = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return error != null && f.Building.Adaptations == 1 && f.Building.Draft.Id == "factory"
                && !f.Building.IsHq && !f.Building.IsDone && !f.Building.Claimed
                && f.Building.Volume == 45f && f.Building.StructureResourceContainer.Capacity == 90
                && f.Building.StateMachine.CurrentState.StateType == "Abandoned"
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms)
                && NetCoop.OwnerOfStructure(f.Building) == null && NetBases.Of("p2") == null
                && NetAdopt.ClaimCount == 0;
        });
        Case(check, "HQ recovery: a saved failed native rollback blocks duplicate headquarters and resumes the same building", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); f.Building.ThrowHqBeforeComplete = true;
            f.Building.StateMachine.ThrowRestoreAfterEnterOnce = true;
            string first = NetBasesPatches.Claim(f.Building, "p2", 1f);
            List<NetAdopt.SaveData> saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetAdopt.SaveData>>(
                Newtonsoft.Json.JsonConvert.SerializeObject(NetAdopt.ExportClaims()));
            bool retained = first != null && saved.Count == 1 && saved[0].Recovery != null;
            NetAdopt.Reset(); NetAdopt.ImportClaims(saved);
            var other = new NativeBuilding { Id = "replacement-during-hq-rollback", Purse = f.OriginalRooms };
            other.StateMachine.State.Purse = f.OriginalRooms; f.AddBuilding(other);
            string replacement = NetBasesPatches.Claim(other, "p2", 1f);
            string premature = NetBasesPatches.Claim(f.Building, "p2", 1f);
            bool reserved = replacement != null && premature != null && other.Adaptations == 0
                && f.Building.Adaptations == 1 && NetBases.Of("p2") == null;
            f.Set(typeof(ZenjectExtensions.Installers.GameInitializer), "IsGameStarted", true);
            f.Set(typeof(Ifz.SaveHandler), "LoadingData", false);
            f.Set(typeof(GameBridge), "_stockrooms", f.OriginalRooms);
            bool restored = NetAdopt.Tick(0f).Count == 0 && NetAdopt.ExportClaims().Count == 0
                && f.Building.Draft.Id == "factory" && NetCoop.OwnerOfStructure(f.Building) == null
                && f.Building.StateMachine.RestoreCalls == 2
                && f.Building.Volume == 45f && f.Building.StructureResourceContainer.Capacity == 90
                && ReferenceEquals(f.Building.Purse, f.OriginalRooms);
            f.Building.ThrowHqBeforeComplete = false;
            string retry = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return retained && reserved && restored && retry == null && f.Building.Adaptations == 2
                && NetBases.Of("p2") != null && NetBases.Of("p2").Key == f.Building.Id;
        });
        Case(check, "HQ relocation: the old native HQ becomes an unclaimed warehouse that can be occupied again", delegate(Fixture f)
        {
            f.ConfigureHeadquarters();
            var next = new NativeBuilding { Id = "relocated", Purse = f.OriginalRooms };
            next.StateMachine.State.Purse = f.OriginalRooms; f.AddBuilding(next);
            if (NetBasesPatches.Claim(f.Building, "p2", 1f) != null) return false;
            var store = f.Building.StructureResourceContainer;
            f.Building.Generated = true;
            f.Creators.StructuresWithSquadCreator.Add(f.Building);
            f.EnableStockroomRetirement(f.Building);
            string relocation = NetBasesPatches.Claim(next, "p2", 1f);
            if (relocation != null) throw new InvalidOperationException("relocation failed: " + relocation);
            bool released = next.IsHq && NetBases.Of("p2").Key == next.Id && !f.Building.IsHq
                && f.Building.Draft.Id == "bld_warehouse" && f.Building.IsDone && f.Building.Adaptations == 1
                && !f.Building.IsClaimedByPlayer && NetCoop.OwnerOfStructure(f.Building) == null
                && ReferenceEquals(store, f.Building.StructureResourceContainer)
                && f.Creators.SquadCreatorRemovals == 1 && f.Squads.SquadDecreases == 1
                && f.PeerRooms.RemovedStockrooms == 1 && f.PeerRooms.Stockrooms.Count == 0;
            var changes = NetAdopt.CompletedChanges();
            bool reported = changes.Exists(op => op.Key == f.Building.Id && op.DraftId == "bld_warehouse");
            bool repeated = NetAdopt.CompletedChanges().Exists(op => op.Key == f.Building.Id && op.DraftId == "bld_warehouse");
            if (!released)
                throw new InvalidOperationException("old HQ was not released: claimed=" + f.Building.IsClaimedByPlayer
                    + " owner=" + (NetCoop.OwnerOfStructure(f.Building) ?? "none")
                    + " draft=" + f.Building.Draft.Id + " done=" + f.Building.IsDone
                    + " adaptations=" + f.Building.Adaptations
                + " store=" + ReferenceEquals(store, f.Building.StructureResourceContainer)
                + " creators=" + f.Creators.SquadCreatorRemovals
                + " slots=" + f.Squads.SquadDecreases
                + " stockrooms=" + f.PeerRooms.RemovedStockrooms);
            string reclaim = NetBasesPatches.Claim(f.Building, "p2", 1f);
            if (!reported || repeated || reclaim != null || !f.Building.IsHq
                || NetBases.Of("p2") == null || NetBases.Of("p2").Key != f.Building.Id
                || !ReferenceEquals(store, f.Building.StructureResourceContainer))
                throw new InvalidOperationException("old HQ could not be reoccupied: reported=" + reported
                    + " repeated=" + repeated + " " + (reclaim ?? "wrong resulting home"));
            return true;
        });
        Case(check, "HQ relocation: a failed move keeps the previous native home", delegate(Fixture f)
        {
            f.ConfigureHeadquarters();
            var next = new NativeBuilding { Id = "failed-move", Purse = f.OriginalRooms, ThrowHqBeforeComplete = true };
            next.StateMachine.State.Purse = f.OriginalRooms; f.AddBuilding(next);
            return NetBasesPatches.Claim(f.Building, "p2", 1f) == null
                && NetBasesPatches.Claim(next, "p2", 1f) != null && f.Building.IsHq && !next.IsHq
                && NetBases.Of("p2").Key == f.Building.Id;
        });
        Case(check, "City refresh: completed changes use the native adapted set, not every empty city block", delegate(Fixture f)
        {
            f.ConfigureHeadquarters();
            if (NetBasesPatches.Claim(f.Building, "p2", 1f) != null) return false;
            var city = new LargeCity();
            f.UseCity(city);
            var changes = NetAdopt.CompletedChanges();
            return changes.Count == 1 && changes[0].Key == f.Building.Id && city.Visits == 0;
        });
        Case(check, "HQ recovery: a completed native conversion survives a throwing terminal callback without adapting twice", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); f.Building.ThrowHqAfterComplete = true;
            string error = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return error == null && f.Building.IsHq && f.Building.IsDone && f.Building.Adaptations == 1
                && NetBases.Of("p2") != null && NetAdopt.ClaimCount == 0;
        });
        Case(check, "HQ recovery: a native headquarters in repair is not accepted as a completed headquarters", delegate(Fixture f)
        {
            f.ConfigureHeadquarters(); f.Building.SetDraft(new NativeDraft { Id = "bld_hq" });
            f.Building.Repairing = true; f.Building.Claimed = true;
            NetCoop.BindStructure(f.Building, "p2");
            string error = NetBasesPatches.Claim(f.Building, "p2", 1f);
            return error != null && NetBases.Of("p2") == null && f.Building.Adaptations == 0;
        });
        Case(check, "Population recovery: a pre-attributed child's failed housing survives save and retry without extra children", delegate(Fixture f)
        {
            var citizens = new SeedRegistry { BindDuringCreation = true, FailChildHousingOnce = true };
            var workers = new SeedWorkers(citizens);
            var hostChild = new SeedResident { Id = "existing-host-child", IsChild = true };
            citizens.Citizens.Add(hostChild); NetPopulation.Bind(hostChild, "p0");
            NetCoop.BindStructure(f.Building, "p2"); f.Set(typeof(NetPopulation), "Active", (Func<bool>)(() => true));
            string first = NetPopulation.Seed("p2", f.Building, workers, citizens, 0, 1);
            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<NetPopulation.SaveData>(
                Newtonsoft.Json.JsonConvert.SerializeObject(NetPopulation.Export()));
            NetPopulation.Reset(); NetPopulation.Import(data);
            string resumed = NetPopulation.Seed("p2", f.Building, workers, citizens, 0, 1);
            NetPopulation.SaveData completed = NetPopulation.Export();
            return first != null && resumed == null && citizens.Citizens.Count == 2
                && ReferenceEquals(citizens.Citizens[1].HouseData.House, f.Building)
                && NetPopulation.OwnerOf(hostChild) == "p0" && hostChild.HouseData.House == null
                && completed.Seeds["p2"].Children == 1 && completed.Seeds["p2"].Created.Count == 1;
        });
        Case(check, "Adoption recovery: a rollback callback that throws after changing state is retried before retiring recovery", delegate(Fixture f)
        {
            f.Building.ThrowDuringEnter = true; f.Building.StateMachine.ThrowRestoreAfterEnterOnce = true;
            int handle; string first = NetAdopt.Start("factory", 12f, 30f, out handle);
            bool held = first != null && NetAdopt.ClaimCount == 1
                && f.Building.StateMachine.CurrentState.StateType == "Abandoned";
            return held && NetAdopt.Tick(0f).Count == 0 && NetAdopt.ClaimCount == 0
                && f.Building.StateMachine.RestoreCalls == 2
                && NetCoop.OwnerOfStructure(f.Building) == null;
        });
    }

    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> test)
    {
        bool passed = false; string detail = "";
        try { using (var fixture = new Fixture()) passed = test(fixture); }
        catch (Exception e) { detail = e.GetBaseException().Message; }
        check(name, passed, detail);
    }

    private sealed class LargeCity
    {
        internal int Visits;
        internal IEnumerable All(NativeBuilding adapted)
        {
            var empty = new NativeBuilding();
            for (int i = 0; i < 30000; i++) { Visits++; yield return empty; }
            yield return adapted;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> Fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<Type, object[]> Resolved = new Dictionary<Type, object[]>();
        private readonly string PreviousOwner = NetCoop.CurrentOwner;
        private readonly Controllers.BuildingsController Buildings = new Controllers.BuildingsController();
        internal readonly NativeAdoptPersistenceRegressionTests.NativeRooms OriginalRooms = new NativeAdoptPersistenceRegressionTests.NativeRooms();
        internal readonly NativeAdoptPersistenceRegressionTests.NativeRooms PeerRooms =
            new NativeAdoptPersistenceRegressionTests.NativeRooms();
        internal readonly NativeBuilding Building = new NativeBuilding();
        internal readonly Controllers.AdaptController Adapter = new Controllers.AdaptController();
        internal readonly Gameplay.Units.SquadCreatorController Creators = new Gameplay.Units.SquadCreatorController();
        internal readonly Gameplay.Units.SquadsController Squads = new Gameplay.Units.SquadsController();

        internal Fixture()
        {
            NetAdopt.Reset(); NetCoop.Reset(); NetCoop.Arm(); NetBases.Reset(); NetCoop.Enter("p2");
            Building.Purse = OriginalRooms; Building.StateMachine.State.Purse = OriginalRooms;
            Buildings.Buildings = new[] { Building };
            Cache(typeof(Controllers.BuildingsController), Buildings);
            Cache(typeof(Controllers.AdaptController), Adapter);
            Cache(typeof(Gameplay.Units.SquadCreatorController), Creators);
            Cache(typeof(Gameplay.Units.SquadsController), Squads);
            Set(typeof(NetPopulation), "<Bound>k__BackingField", false);
            Set(typeof(NetBuild), "BuilderSource", (Func<float, float, object[]>)(delegate { return new object[0]; }));
            Set(typeof(NetBuild), "_stateMachine", typeof(NativeBuilding).GetField("StateMachine"));
            Set(typeof(NetBuild), "_structureType", typeof(NativeBuilding));
            Set(typeof(NetBuild), "_constructingState", typeof(NativeState));
            Set(typeof(NetAdopt), "_bound", true); Set(typeof(NetAdopt), "_partialBound", true);
            Set(typeof(NetAdopt), "_buildingType", typeof(NativeBuilding));
            Set(typeof(NetAdopt), "_buildings", typeof(Controllers.BuildingsController).GetProperty("Buildings"));
            foreach (string entry in new[] { "_isClaimed:IsClaimedByPlayer", "_canAdapt:CanAdapt", "_draft:Draft",
                "_buildWork:BuildWork", "_partialProp:PartialBuildingHandler" })
            { string[] pair = entry.Split(':'); Set(typeof(NetAdopt), pair[0], typeof(NativeBuilding).GetProperty(pair[1])); }
            Set(typeof(NetAdopt), "_isDone", typeof(NativeBuilding).GetProperty("IsDone").GetGetMethod());
            Set(typeof(NetAdopt), "_isStanding", typeof(NativeBuilding).GetMethod("IsStanding"));
            Set(typeof(NetAdopt), "_getId", typeof(NativeBuilding).GetMethod("GetId"));
            Set(typeof(NetAdopt), "_markClaimed", typeof(NativeBuilding).GetMethod("MarkAsClaimedByPlayer"));
            Set(typeof(NetAdopt), "_startFullAdapt", typeof(Controllers.AdaptController).GetMethod("StartFullAdapt"));
            Set(typeof(NetAdopt), "_canBeFullyAdapted", typeof(Controllers.AdaptController).GetMethod("CanBeFullyAdapted"));
            Set(typeof(NetAdopt), "_startAdapt", typeof(NativeBuilding).GetMethod("StartAdapt"));
            Set(typeof(NetAdopt), "_startExtraAdapt", typeof(NativeBuilding).GetMethod("StartExtraAdapt"));
            Set(typeof(NetAdopt), "_materialField", typeof(NativeBuilding).GetField("BuildingMaterialChanger"));
            Set(typeof(NetAdopt), "_setStyle", typeof(NativeMaterial).GetMethod("SetAdaptationStyle"));
            Set(typeof(NetAdopt), "_setTarget", typeof(NativePartial).GetMethod("SetTargetValue"));
            Set(typeof(NetAdopt), "_setProgress", null); Set(typeof(NetAdopt), "_setCompleted", null);
            Set(typeof(NetAdopt), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetAdopt), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            Set(typeof(NetTreasury), "_typesResolved", false); Set(typeof(NetTreasury), "_resourceIdType", null);
            Set(typeof(NetTreasury), "_tryAddStockroom", typeof(NativeAdoptPersistenceRegressionTests.NativeRooms).GetMethod("TryAddStockroom"));
            NetTreasury.Get("res_wood");
            object seat = ((IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null))["p2"];
            seat.GetType().GetField("Native").SetValue(seat, true);
            seat.GetType().GetField("Controller").SetValue(seat, PeerRooms);
            seat.GetType().GetField("Container").SetValue(seat, PeerRooms.Container);
            Set(typeof(NetTreasury), "_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            Set(typeof(NetTreasury), "_getQuantity", PeerRooms.Container.GetType().GetMethod("GetResourceQuantity"));
            Building.transform.position = new UnityEngine.Vector3(12f, 0f, 30f);
        }

        internal void Set(Type type, string name, object value)
        {
            FieldInfo field = type.GetField(name, Static);
            if (!Fields.ContainsKey(field)) Fields[field] = field.GetValue(null);
            field.SetValue(null, value);
        }
        private void Cache(Type type, object value)
        {
            var values = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
            var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
            Resolved[type] = new[] { values.Contains(type) ? values[type] : null, times.Contains(type) ? times[type] : null };
            values[type] = value; times[type] = UnityEngine.Time.unscaledTime;
        }
        internal void Start(bool extra)
        {
            int handle; string error;
            if (extra)
            {
                Building.Done = Building.Claimed = true; NetCoop.BindStructure(Building, "p2");
                error = NetAdopt.StartPartial(Building.Id, "factory", false, 0.8f, true);
            }
            else error = NetAdopt.Start("factory", 12f, 30f, out handle);
            if (error != null || NetAdopt.ClaimCount != 1) throw new InvalidOperationException("fixture start failed: " + error);
        }
        internal void ConfigureHeadquarters()
        {
            HeadquartersData.Instance.Missing = false;
            Set(typeof(NetBasesPatches), "_adaptImmediately", typeof(NativeBuilding).GetMethod("AdaptImmediately"));
            Set(typeof(NetBasesPatches), "_datasType", typeof(HeadquartersData));
            Set(typeof(NetBasesPatches), "_datasInstance", typeof(HeadquartersData).GetProperty("Instance"));
            Set(typeof(NetBasesPatches), "_getDraftById", typeof(HeadquartersData).GetMethod("GetPlaceableObjectDraftById"));
            Set(typeof(NetBasesPatches), "_styleEnum", typeof(AdaptationStyle));
            Set(typeof(NetBasesPatches), "_getId", typeof(NativeBuilding).GetMethod("GetId"));
            Set(typeof(NetBasesPatches), "_getPosition", typeof(NativeBuilding).GetProperty("Position").GetGetMethod());
        }
        internal void EnableStockroomRetirement(object building)
        {
            PeerRooms.Stockrooms.Add(building);
            Set(typeof(NetTreasury), "_stockrooms",
                typeof(NativeAdoptPersistenceRegressionTests.NativeRooms).GetField("Stockrooms",
                    BindingFlags.Public | BindingFlags.Instance));
            Set(typeof(NetTreasury), "_removeStockroom",
                typeof(NativeAdoptPersistenceRegressionTests.NativeRooms).GetMethod("RemoveStockroom",
                    BindingFlags.NonPublic | BindingFlags.Instance));
            object seat = ((IDictionary)typeof(NetTreasury)
                .GetField("Purses", Static).GetValue(null))["p2"];
            seat.GetType().GetField("Native").SetValue(seat, true);
            seat.GetType().GetField("Controller").SetValue(seat, PeerRooms);
        }
        internal void AddBuilding(NativeBuilding building) { Buildings.Buildings = new[] { Building, building }; }
        internal void UseCity(LargeCity city)
        { Buildings.Buildings = city.All(Building); Buildings.AdaptedBuildings = new[] { Building }; }
        public void Dispose()
        {
            NetAdopt.Reset(); NetCoop.Reset(); NetBases.Reset(); NetCoop.Enter(PreviousOwner);
            HeadquartersData.Instance.Missing = false;
            foreach (var pair in Fields) pair.Key.SetValue(null, pair.Value);
            var values = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
            var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
            foreach (var pair in Resolved)
            {
                if (pair.Value[0] == null) values.Remove(pair.Key); else values[pair.Key] = pair.Value[0];
                if (pair.Value[1] == null) times.Remove(pair.Key); else times[pair.Key] = pair.Value[1];
            }
        }
    }

    public enum AdaptationStyle { Vertical, Horizontal }
    public sealed class NativeMaterial
    {
        public AdaptationStyle Style;
        public void SetAdaptationStyle(AdaptationStyle style) { Style = style; }
    }
    public sealed class NativePartial
    {
        public float TargetValue = 1f;
        public float CurrentPartialValue { get; set; }
        public void SetTargetValue(float value) { TargetValue = value; }
    }
    public sealed class NativeState
    {
        public NativeAdoptPersistenceRegressionTests.NativeRooms Purse;
        public string StateType = "Abandoned";
    }
    public sealed class NativeMachine
    {
        private readonly NativeBuilding _building;
        private readonly Dictionary<int, NativeState> _structureStates = new Dictionary<int, NativeState> { { 1, new NativeState() } };
        public bool ThrowRestoreOnce, ThrowRestoreAfterEnterOnce;
        public int RestoreFailures, RestoreCalls;
        public NativeMachine(NativeBuilding building) { _building = building; }
        public NativeState State { get { return _structureStates[1]; } }
        public NativeState CurrentState { get { return State; } }
        public void ChangeTo(string state, bool silently = false)
        {
            if (state == "Abandoned") RestoreCalls++;
            if (state == "Abandoned" && RestoreFailures > 0)
            { RestoreFailures--; throw new InvalidOperationException("native restoration remains unavailable"); }
            if (state == "Abandoned" && ThrowRestoreOnce)
            { ThrowRestoreOnce = false; throw new InvalidOperationException("native restoration transient"); }
            State.StateType = state; _building.Constructing = state == "Constructing";
            _building.Extra = state == "ExtraAdapting"; _building.Done = state == "Completed";
            if (state == "Abandoned")
            {
                _building.SetDraft(new NativeDraft());
                if (ThrowRestoreAfterEnterOnce)
                { ThrowRestoreAfterEnterOnce = false; throw new InvalidOperationException("native restoration callback transient"); }
            }
        }
    }
    public sealed class NativeWork
    {
        public NativeAdoptPersistenceRegressionTests.NativeRooms Purse;
        public bool Done; public bool IsDone { get { return Done; } }
    }
    public sealed class NativeDraft { public string Id = "factory"; }
    public sealed class NativeStorage
    {
        public int Capacity { get; private set; } = 90;
        public bool SetCapacity(int capacity, bool force = false) { Capacity = capacity; return true; }
    }
    public sealed class HeadquartersData
    {
        public static HeadquartersData Instance { get; } = new HeadquartersData();
        public bool Missing;
        public NativeDraft GetPlaceableObjectDraftById(string id) { return Missing ? null : new NativeDraft { Id = id }; }
    }
    public sealed class NativeBuilding : UnityEngine.MonoBehaviour
    {
        public string Id = "adoption-lifecycle";
        public bool ThrowBeforeStart, NoopStart, ThrowDoneOnce, ThrowDuringEnter, ThrowAfterStart, Done, Claimed, Constructing, Extra;
        public int StartCalls, Adaptations;
        public bool ThrowHqBeforeComplete, ThrowHqAfterComplete, Repairing;
        public bool Generated;
        public bool IsHq { get { return (Done || Repairing || Extra) && Draft.Id == "bld_hq"; } }
        public UnityEngine.Vector3 Position { get { return transform.position; } }
        public NativeAdoptPersistenceRegressionTests.NativeRooms Purse;
        public NativeWork ProductionWork;
        private float _volume = 45f;
        public float Volume { get { return _volume; } }
        public void SetVolume(float volume) { _volume = volume; }
        public NativeStorage StructureResourceContainer { get; } = new NativeStorage();
        public NativeMachine StateMachine;
        public NativeMaterial BuildingMaterialChanger = new NativeMaterial();
        public NativePartial PartialBuildingHandler { get; } = new NativePartial();
        public NativeWork BuildWork { get; private set; }
        public NativeWork ExtraAdaptationWork { get; private set; }
        public NativeDraft Draft { get; private set; } = new NativeDraft();
        public NativeBuilding() { StateMachine = new NativeMachine(this); }
        public bool IsDone
        { get { if (ThrowDoneOnce) { ThrowDoneOnce = false; throw new InvalidOperationException("native status transient"); } return Done; } }
        public bool IsClaimedByPlayer { get { return Claimed; } }
        public bool IsConstructing { get { return Constructing; } }
        public bool IsExtraAdapting { get { return Extra; } }
        public bool CanAdapt { get { return !Constructing && !Done; } }
        public bool CanExtraAdapt { get { return Done; } }
        public bool IsStanding() { return true; }
        public string GetId() { return Id; }
        public void MarkAsClaimedByPlayer() { Claimed = true; }
        public void MarkAsUnclaimedByPlayer() { Claimed = false; }
        public void SetDraft(NativeDraft draft) { Draft = draft; if (Generated) Claimed = false; }
        public void StartAdapt(object draft)
        {
            StartCalls++;
            if (ThrowBeforeStart) throw new InvalidOperationException("native start rejected");
            if (NoopStart) return;
            Constructing = true; Done = false; StateMachine.CurrentState.StateType = "Constructing";
            if (ThrowDuringEnter) throw new InvalidOperationException("native constructor failed before work");
            BuildWork = new NativeWork { Purse = Purse };
            if (ThrowAfterStart) throw new InvalidOperationException("native tail callback failed after work");
        }
        public void StartExtraAdapt()
        {
            StartCalls++; Extra = true; Done = false; StateMachine.CurrentState.StateType = "ExtraAdapting";
            ExtraAdaptationWork = new NativeWork { Purse = Purse };
        }
        public void AdaptImmediately(NativeDraft draft, AdaptationStyle style, float partial, bool reset = true, bool force = true)
        {
            Adaptations++; _volume = 200f; StructureResourceContainer.SetCapacity(400);
            SetDraft(draft); StateMachine.ChangeTo("Constructing");
            if (ThrowHqBeforeComplete) throw new InvalidOperationException("native HQ completion failed");
            StateMachine.ChangeTo("Completed"); Claimed = true;
            if (ThrowHqAfterComplete) throw new InvalidOperationException("native HQ terminal callback failed");
        }
    }
    public sealed class SeedHousing
    {
        private object _house;
        public bool FailOnce;
        public object House
        {
            get { return _house; }
            set
            {
                if (FailOnce) { FailOnce = false; throw new InvalidOperationException("native housing failed"); }
                _house = value;
            }
        }
    }
    public sealed class SeedResident
    {
        public string Id; public bool IsChild;
        public SeedHousing HouseData { get; } = new SeedHousing();
    }
    public sealed class SeedRegistry
    {
        public bool BindDuringCreation, FailChildHousingOnce;
        public List<SeedResident> Citizens { get; } = new List<SeedResident>();
        public void MakeBabies(int count, bool newborns)
        {
            for (int i = 0; i < count; i++)
            {
                var child = new SeedResident { Id = "seed-child-" + Citizens.Count, IsChild = true };
                child.HouseData.FailOnce = FailChildHousingOnce; FailChildHousingOnce = false;
                if (BindDuringCreation) NetPopulation.CitizenPrefix(child);
                Citizens.Add(child);
            }
        }
    }
    public sealed class SeedWorkers
    {
        private readonly SeedRegistry _registry;
        public SeedWorkers(SeedRegistry registry) { _registry = registry; }
        public SeedResident[] CreateNewWorkers(int amount, UnityEngine.Vector3 position)
        {
            var person = new SeedResident { Id = "seed-repair-" + _registry.Citizens.Count };
            person.HouseData.FailOnce = _registry.Citizens.Count == 0;
            _registry.Citizens.Add(person); return new[] { person };
        }
    }
    public sealed class InitialPopulationWorkers
    {
        public void GetInitialPopulation(int adults, int children, out int selectedAdults, out int selectedChildren)
        { selectedAdults = 1; selectedChildren = 0; }
    }
    public enum OpeningTrait { OneManStand, MilitaristicGroup }
    public sealed class OpeningTraits
    {
        public bool IsTraitActive(OpeningTrait trait) { return trait == OpeningTrait.MilitaristicGroup; }
    }
    public sealed class TraitAwareSquadsCreator
    {
        public readonly List<bool> Flags = new List<bool>();
        private readonly OpeningTraits _traitsController = new OpeningTraits();
        public object TransformCiviliansToSquadAtBuilding(object home, bool makeThemMilitaristic)
        { Flags.Add(makeThemMilitaristic); return null; }
    }
}
