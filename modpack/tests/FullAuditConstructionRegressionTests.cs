using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditConstructionRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static Type Bridge { get { return typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetConstructionOrders"); } }
    private static object Call(string name, params object[] args)
    { return Bridge == null ? null : Bridge.GetMethod(name, Static).Invoke(null, args); }
    private static void Set(string name, object value)
    { if (Bridge != null) Bridge.GetField(name, Static).SetValue(null, value); }
    private static bool Guest;
    private static readonly List<object> Sent = new List<object>();
    private static void Capture(object intent) { Sent.Add(intent); }
    private static List<NetMessage> Baseline()
    { var result = new List<NetMessage>(); var stream = Call("BaselineStream") as IEnumerable; if (stream != null) foreach (object item in stream) if (item is NetMessage) result.Add((NetMessage)item); return result; }
    private static void ReceiveAll(List<NetMessage> messages)
    { foreach (NetMessage message in messages) Call("Receive", message); }
    internal static void Run(Action<string, bool, string> check)
    {
        var oldStructures = NetCoop.ExportStructureOwners(); string oldOwner = NetCoop.CurrentOwner;
        var saved = new Dictionary<FieldInfo, object>();
        if (Bridge != null) foreach (FieldInfo f in Bridge.GetFields(Static)) if (!f.IsLiteral && !f.IsInitOnly) saved[f] = f.GetValue(null);
        Func<bool> oldActive = NetWorkOrders.Active, oldGuest = NetWorkOrders.GuestMode;
        try
        {
            Call("Reset"); NetWorkOrders.Reset(); Sent.Clear(); Guest = false;
            Set("Active", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => Guest));
            Set("CanSend", (Func<bool>)(() => true)); Set("MySeat", (Func<string>)(() => "p2"));
            if (Bridge != null)
            {
                FieldInfo submit = Bridge.GetField("Submit", Static);
                submit.SetValue(null, Delegate.CreateDelegate(submit.FieldType, typeof(FullAuditConstructionRegressionTests).GetMethod("Capture", Static)));
            }
            var currentScavenge = new CurrentScavengeBuilding();
            object currentWork = Call("CreateScavengeWork", currentScavenge);
            check("Construction scavenge: the current split initializer creates the native empty work without the removed legacy method",
                currentScavenge.TryCalls == 1 && ReferenceEquals(currentWork, currentScavenge.ScavengeWork),
                "calls=" + currentScavenge.TryCalls + " created=" + (currentWork != null));
            var legacyScavenge = new LegacyScavengeBuilding();
            object legacyWork = Call("CreateScavengeWork", legacyScavenge);
            check("Construction scavenge: the legacy initializer remains the fallback on 0.26.12.2",
                legacyScavenge.LegacyCalls == 1 && ReferenceEquals(legacyWork, legacyScavenge.ScavengeWork),
                "calls=" + legacyScavenge.LegacyCalls + " created=" + (legacyWork != null));
            var overloadedScavenge = new OverloadedScavengeBuilding();
            object overloadedWork = null;
            bool overloadedThrew = false;
            try { overloadedWork = Call("CreateScavengeWork", overloadedScavenge); }
            catch (TargetInvocationException) { overloadedThrew = true; }
            check("Construction scavenge: a same-arity IGroup overload cannot shadow the resource-list initializer",
                !overloadedThrew && overloadedScavenge.GroupCalls == 0 && overloadedScavenge.TryCalls == 1
                    && ReferenceEquals(overloadedWork, overloadedScavenge.ScavengeWork),
                "threw=" + overloadedThrew + " group=" + overloadedScavenge.GroupCalls
                    + " try=" + overloadedScavenge.TryCalls + " created=" + (overloadedWork != null));
            NetWorkOrders.Active = () => true; NetWorkOrders.GuestMode = () => Guest;
            var source = new Building(); source.Start(false);
            source.PartialBuildingHandler.TargetValue = .75f; source.PartialBuildingHandler.CurrentPartialValue = .3f;
            source.BuildWork.ProgressValue = .4f; source.BuildWork.Cost[Resource.res_wood] = 6; source.BuildWork.TotalCost[Resource.res_wood] = 10;
            source.BuildWork.UsedResources[Resource.res_wood] = 4;
            source.ScavengeWork = new Scavenge { _timeToScavenge = 100f, _timeLeftToScavenge = 20f };
            NetCoop.BindStructure(source, "p2"); NetCoop.Enter("p2");
            List<object> candidates = new List<object> { source }; Set("Snapshot", (Func<List<object>>)(() => candidates));
            List<NetMessage> baseline = Baseline();
            check("Construction authority: the late-join baseline contains unfinished city adaptation", baseline.Count > 0, "messages=" + baseline.Count);
            var panel = new Panel { _displayedWork = source.BuildWork, Structure = source };
            Guest = true; ReceiveAll(baseline);
            object allow = Call("CancelFromPanel", panel);
            check("Construction authority: native cancel sends an intent without refunding or removing local workers", Equals(allow, false) && Sent.Count == 1 && source.BuildWork.CancelCalls == 0, "sent=" + Sent.Count + " cancelled=" + source.BuildWork.CancelCalls);
            Guest = false;
            string refused = Sent.Count == 0 ? "missing intent" : Call("Execute", Sent[0]) as string;
            check("Construction authority: the host uses native cancel once and preserves its material refund", refused == null && source.BuildWork.CancelCalls == 1 && source.Refunded == 4 && source.StateMachine.CurrentState.StateType == NativeState.Abandoned, refused ?? "refund=" + source.Refunded);
            int calls = source.BuildWork.CancelCalls;
            string stale = Sent.Count == 0 ? null : Call("Execute", Sent[0]) as string;
            check("Construction authority: an already-cancelled work cannot refund a second time", stale != null && source.BuildWork.CancelCalls == calls && source.Refunded == 4, stale);
            source.Start(false); baseline = Baseline(); Guest = true; ReceiveAll(baseline);
            Sent.Clear(); panel._displayedWork = source.BuildWork; Call("CancelFromPanel", panel); Guest = false;
            source.Start(false); string replaced = Sent.Count == 0 ? null : Call("Execute", Sent[0]) as string;
            check("Construction authority: a stale cancellation cannot cancel a replacement native job", replaced != null && source.BuildWork.CancelCalls == 0, replaced);
            baseline = Baseline(); Guest = true; ReceiveAll(baseline); Sent.Clear(); panel._displayedWork = source.BuildWork; Call("CancelFromPanel", panel); Guest = false;
            NetCoop.Enter("p3"); string other = Sent.Count == 0 ? null : Call("Execute", Sent[0]) as string;
            check("Construction authority: another colony cannot cancel the owner's building", other != null && source.BuildWork.CancelCalls == 0, other); NetCoop.Enter("p2");
            Guest = true; Set("CanSend", (Func<bool>)(() => false)); Sent.Clear(); Call("CancelFromPanel", panel);
            check("Construction authority: a guest without a ready world keeps the native work untouched", Sent.Count == 0 && source.BuildWork.CancelCalls == 0, "sent=" + Sent.Count);
            Set("CanSend", (Func<bool>)(() => true));
            object simulate = Call("SimulationPrefix");
            check("Construction authority: the guest cannot advance native construction or scavenge work", Equals(simulate, false), "allow=" + simulate);
            Guest = false; object hostSimulate = Call("SimulationPrefix");
            check("Construction authority: the host retains native simulation", Equals(hostSimulate, true), "allow=" + hostSimulate);
            Set("Active", (Func<bool>)(() => false)); Guest = true;
            check("Construction authority: disabling the layer restores native cancel and simulation", Equals(Call("CancelFromPanel", panel), true) && Equals(Call("SimulationPrefix"), true), "native controls remain available offline");
            Set("Active", (Func<bool>)(() => true)); Guest = false;
            source.PartialBuildingHandler.TargetValue = .8f; source.PartialBuildingHandler.CurrentPartialValue = .32f; source.BuildWork.ProgressValue = .4f;
            baseline = Baseline();
            var local = new Building(); local.StateMachine.ChangeTo(NativeState.Abandoned, false); candidates = new List<object> { local }; Guest = true;
            ReceiveAll(baseline); Call("ApplyPending");
            check("Construction mirror: a remote city building enters native construction with the host's exact geometry", local.StartCalls == 1 && local.IsConstructing && Math.Abs(local.PartialBuildingHandler.TargetValue - .8f) < .001f && Math.Abs(local.PartialBuildingHandler.CurrentPartialValue - .32f) < .001f, "starts=" + local.StartCalls + " partial=" + local.PartialBuildingHandler.CurrentPartialValue);
            check("Construction mirror: worker progress and material ledgers come from the host", local.BuildWork != null && Math.Abs(local.BuildWork.Progress - .4f) < .001f && local.BuildWork.Cost[Resource.res_wood] == source.BuildWork.Cost[Resource.res_wood], "progress=" + (local.BuildWork == null ? -1f : local.BuildWork.Progress));
            ReceiveAll(baseline); Call("ApplyPending");
            check("Construction mirror: duplicate state does not recreate native work or spend materials", local.StartCalls == 1 && local.Refunded == 0, "starts=" + local.StartCalls + " refunded=" + local.Refunded);
            int beforePending = Convert.ToInt32(Call("PendingCount") ?? -1);
            bool rejected = false;
            try { if (baseline.Count > 1) { byte[] bytes = baseline[1].Payload; var shortBytes = new byte[bytes.Length - 1]; Array.Copy(bytes, shortBytes, shortBytes.Length); Call("Receive", new NetMessage(32, shortBytes)); } }
            catch (TargetInvocationException) { rejected = true; }
            check("Construction mirror: a truncated snapshot cannot partially replace the pending state", rejected && Convert.ToInt32(Call("PendingCount") ?? -2) == beforePending, "rejected=" + rejected);
            Call("Reset"); check("Construction mirror: leaving a room clears pending construction state", Equals(Call("PendingCount"), 0), "pending=" + Call("PendingCount"));
            RunEdges(check);
            RunScavengeBaseline(check);
            RunRefundCommit(check);
            RunGuestRosterRetirement(check);

            Call("Reset"); NetWorkOrders.Reset(); Guest = false; NetCoop.Enter("p2");
            var saveBuilding = new Building { Id = "save-window-city" }; saveBuilding.Start(false);
            saveBuilding.BuildWork.ProgressValue = .4f; NetCoop.BindStructure(saveBuilding, "p2");
            candidates = new List<object> { saveBuilding }; Set("Snapshot", (Func<List<object>>)(() => candidates));
            object saveIntent = Activator.CreateInstance(Bridge.GetNestedType("Intent"));
            object saveState = Call("Capture", saveBuilding);
            saveIntent.GetType().GetField("Key").SetValue(saveIntent, saveBuilding.Id);
            saveIntent.GetType().GetField("Slot").SetValue(saveIntent, "BuildWork");
            saveIntent.GetType().GetField("Generation").SetValue(saveIntent,
                saveState.GetType().GetField("Generation").GetValue(saveState));
            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", Static);
            object previousSaveConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                string saveRefusal = Call("Execute", saveIntent) as string;
                check("Construction authority: native construction cancellation is refused during an in-flight save",
                    GameplayPersistence.NativeSaveInProgress && saveRefusal != null
                        && saveBuilding.BuildWork.CancelCalls == 0 && saveBuilding.Refunded == 0,
                    "saveActive=" + GameplayPersistence.NativeSaveInProgress + " cancelled=" + saveBuilding.BuildWork.CancelCalls
                        + " refunded=" + saveBuilding.Refunded);
                GameplayPersistence.NativeSavedPostfix(false, null);
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, previousSaveConfig);
            }
        }
        finally
        {
            Call("Reset"); NetWorkOrders.Reset(); NetWorkOrders.Active = oldActive; NetWorkOrders.GuestMode = oldGuest;
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            NetCoop.ImportStructureOwners(oldStructures); NetCoop.Enter(oldOwner);
        }
    }
    private static void RunEdges(Action<string, bool, string> check)
    {
        Call("Reset"); NetWorkOrders.Reset(); Guest = false; NetCoop.Enter("p2");
        var source = new Building { Id = "epoch-city" }; source.Start(false); NetCoop.BindStructure(source, "p2");
        List<object> candidates = new List<object> { source }; Set("Snapshot", (Func<List<object>>)(() => candidates));
        source.BuildWork.ProgressValue = .2f; List<NetMessage> older = Baseline();
        source.BuildWork.ProgressValue = .7f; List<NetMessage> newer = Baseline();
        var local = new Building { Id = source.Id }; candidates = new List<object> { local }; Guest = true;
        ReceiveAll(newer); ReceiveAll(older);
        check("Construction baseline: a new baseline accepts lower revisions from the authoritative snapshot", local.BuildWork != null && Math.Abs(local.BuildWork.Progress - .2f) < .001f, "progress=" + (local.BuildWork == null ? -1f : local.BuildWork.Progress));
        Guest = false; candidates = new List<object>(); List<NetMessage> empty = Baseline();
        Guest = true; candidates = new List<object> { local }; local.BuildWork.UsedResources[Resource.res_wood] = 9; ReceiveAll(empty);
        check("Construction baseline: absent local construction retires without a guest refund", local.IsAbandoned && local.Refunded == 0 && local.DropResourcesContainer.Resources[Resource.res_wood] == 0f, "phase=" + local.StateMachine.CurrentState.StateType);
        var unrelated = new Panel { Structure = local, _displayedWork = new Work(local, false) };
        check("Construction authority: shared panels preserve unrelated native cancellation", Equals(Call("CancelFromPanel", unrelated), true), "native unrelated work");
        var otherWork = (Work)unrelated._displayedWork; otherWork.UsedResources[Resource.res_wood] = 6;
        bool allowed = Equals(Call("CancelWorkPrefix", otherWork), true); Call("DeleteWorkPrefix", otherWork);
        check("Construction authority: inherited native hooks preserve unrelated work and its refund ledger", allowed && otherWork.UsedResources.ContainsKey(Resource.res_wood), "allow=" + allowed + " ledger=" + otherWork.UsedResources.Count);

        Call("Reset"); NetWorkOrders.Reset(); Guest = false; source = new Building { Id = "extra-city" }; candidates = new List<object> { source }; source.Start(true); NetCoop.BindStructure(source, "p2");
        Action<Store, Resource, float, AddReason> failedListener = delegate { throw new InvalidOperationException("native refund subscriber"); }; source.ResourcesContainer.OnResourceAdded += failedListener;
        source.ExtraAdaptationWork.UsedResources[Resource.res_wood] = 4; source.ExtraAdaptationWork.UsedResources[Resource.res_metal] = 3;
        source.ExtraAdaptationWork.TotalCost[Resource.res_metal] = 3;
        List<NetMessage> extra = Baseline();
        object intent = Activator.CreateInstance(Bridge.GetNestedType("Intent")); intent.GetType().GetField("Key").SetValue(intent, source.Id);
        intent.GetType().GetField("Slot").SetValue(intent, "ExtraAdaptationWork");
        object captured = Call("Capture", source); intent.GetType().GetField("Generation").SetValue(intent, captured.GetType().GetField("Generation").GetValue(captured));
        string first = Call("Execute", intent) as string; source.ResourcesContainer.OnResourceAdded -= failedListener; string second = Call("Execute", intent) as string;
        check("Construction authority: native notification failure cannot undo a committed cancellation or refund it twice", first == null && second != null && source.ResourcesContainer.Resources[Resource.res_wood] == 4f && source.ResourcesContainer.Resources[Resource.res_metal] == 3f, "wood=" + source.ResourcesContainer.Resources[Resource.res_wood] + " metal=" + source.ResourcesContainer.Resources[Resource.res_metal] + " error=" + second);
        check("Construction authority: cancelling extra adaptation preserves ownership", source.IsDone && NetCoop.OwnerOfStructure(source) == "p2", "owner=" + NetCoop.OwnerOfStructure(source));
        Set("Publish", (Action<NetMessage>)(m => { })); Call("PublishState", Call("Capture", source));
        check("Construction retention: published terminal tasks leave the host baseline", Baseline().Count == 2, "messages=" + Baseline().Count);
        var destroyed = new Building { Id = "destroyed-city" }; destroyed.Start(false); NetCoop.BindStructure(destroyed, "p2"); candidates = new List<object> { destroyed }; Baseline();
        UnityEngine.Object.Destroy(destroyed); candidates.Clear(); Call("Tick");
        int retained = ((IDictionary)Bridge.GetField("Records", Static).GetValue(null)).Count;
        check("Construction retention: destroyed native structures release their construction records", retained == 0, "retained=" + retained);
        candidates = new List<object> { source };
        source.Start(true); source.ExtraAdaptationWork.SetStartPartialValue(.25f); source.ExtraAdaptationWork.SetStartHealthDiff(.6f);
        source.PartialBuildingHandler.CurrentPartialValue = .5f; source.PartialBuildingHandler.TargetValue = .8f; source.Health.MaxHp = 150f;
        List<NetMessage> extraMirror = Baseline(); local = new Building { Id = source.Id }; candidates = new List<object> { local }; Guest = true; ReceiveAll(extraMirror);
        check("Construction mirror: extra adaptation preserves the native rollback origin and health range", local.ExtraAdaptationWork != null && Math.Abs(local.ExtraAdaptationWork.StartPartialValue - .25f) < .001f && Math.Abs(local.ExtraAdaptationWork.StartHealthDiff - .6f) < .001f && local.Health.MaxHp == 150f, "start=" + (local.ExtraAdaptationWork == null ? -1f : local.ExtraAdaptationWork.StartPartialValue) + " maxHp=" + local.Health.MaxHp);
        ReceiveAll(empty);
        check("Construction baseline: absent extra adaptation restores its original native geometry", local.IsDone && Math.Abs(local.PartialBuildingHandler.CurrentPartialValue - .25f) < .001f && NetCoop.OwnerOfStructure(local) == "p2", "partial=" + local.PartialBuildingHandler.CurrentPartialValue);

        Call("Reset"); NetWorkOrders.Reset(); Guest = false; source = new Building { Id = "overflow-city" }; source.Start(false); NetCoop.BindStructure(source, "p2");
        source.ResourcesContainer._resources[Resource.res_wood] = float.MaxValue; candidates = new List<object> { source }; List<NetMessage> overflow = Baseline();
        local = new Building { Id = source.Id }; local.ResourcesContainer._resources[Resource.res_wood] = 2f; candidates = new List<object> { local }; Guest = true; bool rejected = false;
        try { ReceiveAll(overflow); } catch (TargetInvocationException) { rejected = true; }
        check("Construction boundary: overflowing container capacity is rejected before native mutation", rejected && local.ResourcesContainer.Resources[Resource.res_wood] == 2f && local.StartCalls == 0, "rejected=" + rejected + " wood=" + local.ResourcesContainer.Resources[Resource.res_wood]);

        Call("Reset"); NetWorkOrders.Reset(); Guest = false; candidates = new List<object>();
        for (int i = 0; i < 32; i++) { var b = new Building { Id = "pending-" + i }; b.Start(false); NetCoop.BindStructure(b, "p2"); candidates.Add(b); }
        List<NetMessage> many = Baseline(); var locals = new List<object>(); foreach (Building b in candidates) locals.Add(new Building { Id = b.Id });
        candidates = new List<object>(); Guest = true; ReceiveAll(many); candidates = locals; int scans = 0; Set("Snapshot", (Func<List<object>>)(() => { scans++; return candidates; })); Call("ApplyPending");
        check("Construction scale: one pending batch resolves against one world snapshot", scans == 1 && Equals(Call("PendingCount"), 0), "scans=" + scans + " pending=" + Call("PendingCount"));
        Call("Reset"); NetWorkOrders.Reset(); Guest = false; candidates = new List<object>();
        for (int i = 0; i < 33; i++) { var b = new Building { Id = "late-" + i }; b.Start(false); NetCoop.BindStructure(b, "p2"); candidates.Add(b); }
        List<NetMessage> late = Baseline(); candidates = new List<object>(); Guest = true; ReceiveAll(late);
        local = new Building { Id = "late-32" }; candidates.Add(local); Call("ApplyPending"); Call("ApplyPending");
        check("Construction scale: unresolved early keys do not starve a late native building", local.IsConstructing && Equals(Call("PendingCount"), 32), "starts=" + local.StartCalls + " pending=" + Call("PendingCount"));

        Call("Reset"); NetWorkOrders.Reset(); Guest = false; candidates = new List<object>(); Set("Snapshot", (Func<List<object>>)(() => candidates));
        var loot = new Scavenge { _timeToScavenge = 100f, _timeLeftToScavenge = 50f }; for (int i = 0; i < 32768; i++) loot.ResourcesToFind.Add(new Crate(Resource.res_wood, 1f, 1f));
        for (int i = 0; i < 24; i++) { var b = new Building { Id = "large-" + i }; b.Start(false); b.ScavengeWork = loot; NetCoop.BindStructure(b, "p2"); candidates.Add(b); }
        List<NetMessage> large = Baseline(); int largest = 0, dataPackets = 0; foreach (NetMessage m in large) if (m.Payload[0] == 1) { dataPackets++; largest = Math.Max(largest, m.Payload.Length); }
        check("Construction transport: a native scavenge baseline splits by encoded bytes before the frame limit", dataPackets > 1 && largest < NetLink.MaxFrameBytes, "packets=" + dataPackets + " largest=" + largest);
    }
    private static void RunScavengeBaseline(Action<string, bool, string> check)
    {
        Call("Reset"); NetWorkOrders.Reset(); Guest = false; NetCoop.Enter("p2");
        var building = new Building { Id = "completed-scavenge-city" };
        building.Start(false); NetCoop.BindStructure(building, "p2");
        building.ScavengeWork = new Scavenge
        {
            _timeToScavenge = 60f,
            _timeLeftToScavenge = 0f,
            _oneDiscoverTime = float.PositiveInfinity,
            _discoverTime = float.PositiveInfinity
        };
        var candidates = new List<object> { building };
        Set("Snapshot", (Func<List<object>>)(() => candidates));
        string failure = null;
        bool accepted = false;
        try
        {
            foreach (NetMessage message in Baseline())
            {
                if (message == null || message.Type != NetConstructionOrders.StateMessage
                    || message.Payload == null || message.Payload.Length < 2 || message.Payload[0] != 1) continue;
                NetMessage filtered = Call("FilterVision", message,
                    new Func<NetAssetVision.Entry, bool>(entry => true)) as NetMessage;
                accepted = filtered != null;
                break;
            }
        }
        catch (TargetInvocationException error)
        {
            failure = error.InnerException == null ? error.Message : error.InnerException.Message;
        }
        check("Construction baseline: completed empty scavenging state stays finite",
            accepted && failure == null,
            failure ?? (accepted ? "baseline state accepted" : "baseline state missing"));
    }
    private static object RefundIntent(Building building)
    {
        Set("Snapshot", (Func<List<object>>)(() => new List<object> { building }));
        object state = Call("Capture", building), intent = Activator.CreateInstance(Bridge.GetNestedType("Intent")); Type type = intent.GetType();
        type.GetField("Key").SetValue(intent, building.Id); type.GetField("Slot").SetValue(intent, building.IsExtraAdapting ? "ExtraAdaptationWork" : "BuildWork");
        type.GetField("Generation").SetValue(intent, state.GetType().GetField("Generation").GetValue(state)); return intent;
    }
    private static void RunRefundCommit(Action<string, bool, string> check)
    {
        for (int mode = 0; mode < 2; mode++)
        {
            Call("Reset"); NetWorkOrders.Reset(); Guest = false; NetCoop.Enter("p2");
            var building = new Building { Id = "save-refund-" + mode }; building.Start(mode == 1); NetCoop.BindStructure(building, "p2");
            Work work = building.CurrentWork; work.TotalCost[Resource.res_metal] = 3; work.UsedResources[Resource.res_wood] = 4; work.UsedResources[Resource.res_metal] = 3;
            var container = new DerivedStore(); if (mode == 1) building.ResourcesContainer = container; else building.DropResourcesContainer = container;
            string saved = null; bool completeAtNotice = true; int added = 0, previous = 0, replacement = 0; Action oldUpdated = () => previous++, newUpdated = () => replacement++;
            container.OnResourcesUpdated += oldUpdated;
            container.OnResourceAdded += delegate(Store c, Resource resource, float amount, AddReason reason)
            {
                added++; completeAtNotice &= work.UsedResources.Count == 0 && container.FinishedDeposits == 2;
                saved = Newtonsoft.Json.JsonConvert.SerializeObject(new RefundSnapshot { Phase = building.StateMachine.CurrentState.StateType, Used = work.UsedResources, Stock = container.Resources });
                container.OnResourcesUpdated -= oldUpdated; container.OnResourcesUpdated -= newUpdated; container.OnResourcesUpdated += newUpdated;
            };
            string error = Call("Execute", RefundIntent(building)) as string;
            var snapshot = saved == null ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<RefundSnapshot>(saved);
            bool snapshotSettled = snapshot != null && snapshot.Used.Count == 0 && snapshot.Phase == (mode == 1 ? NativeState.Completed : NativeState.Abandoned);
            if (snapshot != null)
            {
                var loaded = new Building { Id = "loaded-refund-" + mode }; loaded.Start(mode == 1); NetCoop.BindStructure(loaded, "p2");
                Store loadedContainer = mode == 1 ? loaded.ResourcesContainer : loaded.DropResourcesContainer; foreach (var item in snapshot.Stock) loadedContainer._resources[item.Key] = item.Value;
                foreach (var item in snapshot.Used) loaded.CurrentWork.UsedResources[item.Key] = item.Value; loaded.CurrentWork.TotalCost[Resource.res_metal] = 3;
                Call("Execute", RefundIntent(loaded)); snapshotSettled &= loadedContainer.Resources[Resource.res_wood] == 4f && loadedContainer.Resources[Resource.res_metal] == 3f;
            }
            check("Construction refund snapshot: " + (mode == 1 ? "extra adaptation" : "ordinary construction") + " notifications save a settled ledger and cannot refund again after reload", error == null && completeAtNotice && snapshotSettled, "ready=" + completeAtNotice + " savedSettled=" + snapshotSettled + " error=" + error);
            check("Construction refund notifications: " + mode + " preserves native added-to-updated subscription changes after commit", added == 2 && previous == 0 && replacement == 2, "added=" + added + " previous=" + previous + " replacement=" + replacement);
        }
        for (int failAt = 0; failAt < 2; failAt++)
        {
            Call("Reset"); NetWorkOrders.Reset(); Guest = false; NetCoop.Enter("p2");
            var building = new Building { Id = "prewrite-refund-" + failAt }; building.Start(true); NetCoop.BindStructure(building, "p2"); Work work = building.CurrentWork;
            work.TotalCost[Resource.res_metal] = 3; work.UsedResources[Resource.res_wood] = 4; work.UsedResources[Resource.res_metal] = 3;
            Store container = building.ResourcesContainer; container.FailBefore = failAt == 0 ? Resource.res_wood : Resource.res_metal;
            object intent = RefundIntent(building); string failed = Call("Execute", intent) as string;
            bool pending = failed != null && work.UsedResources.ContainsKey(Resource.res_metal) && (failAt == 0 ? work.UsedResources.ContainsKey(Resource.res_wood) : !work.UsedResources.ContainsKey(Resource.res_wood));
            container.FailBefore = null; string retried = Call("Execute", intent) as string;
            check("Construction refund failure: native rejection before write " + failAt + " preserves unpaid resources and retries without loss or duplication", pending && retried == null && container.Resources[Resource.res_wood] == 4f && container.Resources[Resource.res_metal] == 3f, "pending=" + pending + " wood=" + container.Resources[Resource.res_wood] + " metal=" + container.Resources[Resource.res_metal]);
        }
    }
    public sealed class RefundSnapshot { public NativeState Phase; public Dictionary<Resource, int> Used; public Dictionary<Resource, float> Stock; }
    private static void RunGuestRosterRetirement(Action<string, bool, string> check)
    {
        for (int extra = 0; extra < 2; extra++)
        for (int mode = 0; mode < 3; mode++)
        {
            Call("Reset"); NetWorkOrders.Reset(); Guest = false; NetCoop.Enter("p2");
            var source = new Building { Id = "roster-retire-" + extra + "-" + mode }; source.Start(extra == 1); NetCoop.BindStructure(source, "p2");
            List<object> candidates = new List<object> { source }; Set("Snapshot", (Func<List<object>>)(() => candidates)); List<NetMessage> active = Baseline();
            var local = new Building { Id = source.Id, CleanupOnExit = true }; candidates = new List<object> { local }; Guest = true; ReceiveAll(active);
            var resident = new Resident(); object actualLocalWork = new object(); resident.WorkModule.CurrentWork = actualLocalWork; Work displayed = local.CurrentWork;
            ((IList)GameBridge.Member(displayed, "_workers")).Add(resident); ((HashSet<object>)GameBridge.Member(displayed, "_workersWorking")).Add(resident);
            IDictionary records = (IDictionary)Bridge.GetField("Records", Static).GetValue(null);
            object guestRecord = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(records[source.Id], null);
            Guest = false; candidates = new List<object> { source };
            if (mode == 0) candidates.Clear(); else if (mode == 1) source.Start(extra == 1); else source.CurrentWork.CancelWork();
            List<NetMessage> changed = Baseline(); records[source.Id] = guestRecord; candidates = new List<object> { local }; Guest = true; ReceiveAll(changed);
            bool replaced = mode != 1 || displayed.CancelCalls == 1 && local.CurrentWork != null && !ReferenceEquals(local.CurrentWork, displayed);
            check("Construction guest roster: retiring " + (extra == 0 ? "construction" : "extra adaptation") + " via " + (mode == 0 ? "missing baseline" : mode == 1 ? "replacement" : "terminal state") + " preserves the resident's actual local work", resident.WorkModule.UnassignCalls == 0 && ReferenceEquals(resident.WorkModule.CurrentWork, actualLocalWork) && displayed.Workers.Count == 0 && ((HashSet<object>)GameBridge.Member(displayed, "_workersWorking")).Count == 0 && replaced, "unassigned=" + resident.WorkModule.UnassignCalls + " roster=" + displayed.Workers.Count + " replaced=" + replaced);
        }
        for (int role = 0; role < 3; role++)
        {
            var building = new Building(); building.Start(false); Work work = building.BuildWork; var resident = new Resident(); resident.WorkModule.CurrentWork = work;
            ((IList)GameBridge.Member(work, "_workers")).Add(resident); ((HashSet<object>)GameBridge.Member(work, "_workersWorking")).Add(resident); work.UsedResources[Resource.res_wood] = 4;
            Guest = role != 1; Set("Active", (Func<bool>)(() => role != 2)); Call("DeleteWorkPrefix", work); work.RemoveAllWorkers();
            check("Construction native deletion: " + (role == 0 ? "guest mirror keeps actual assignments" : role == 1 ? "host releases actual workers" : "offline deletion releases actual workers"), resident.WorkModule.UnassignCalls == (role == 0 ? 0 : 1) && (role == 0 ? work.UsedResources.Count == 0 && ReferenceEquals(resident.WorkModule.CurrentWork, work) : work.UsedResources.Count == 1 && resident.WorkModule.CurrentWork == null), "unassigned=" + resident.WorkModule.UnassignCalls + " ledger=" + work.UsedResources.Count);
        }
        Set("Active", (Func<bool>)(() => true));
    }
    public sealed class Resident { public WorkModule WorkModule = new WorkModule(); }
    public sealed class WorkModule { public object CurrentWork; public int UnassignCalls; public void UnassignWork(bool areaWork) { UnassignCalls++; CurrentWork = null; } }
    public enum Resource { res_wood, res_metal }
    public enum AddReason { None }
    public enum NativeState { Abandoned, Constructing, ExtraAdapting, Completed, Empty }
    public sealed class Draft { public string Id = "factory"; }
    public sealed class Partial
    {
        public float TargetValue = 1f, CurrentPartialValue, Lenght = 12f, Rotation = 30f; public Style AdaptationStyle;
        public void SetTargetValue(float v) { TargetValue = v; } public void SetCurrentPartialValue(float v) { CurrentPartialValue = v; }
    }
    public enum Style { Vertical, Horizontal }
    public sealed class Material
    {
        private readonly Building _building; public Material(Building b) { _building = b; }
        public void SetAdaptationStyle(Style style) { _building.PartialBuildingHandler.AdaptationStyle = style; }
        public void SetLength(float v) { _building.PartialBuildingHandler.Lenght = v; } public void SetRotation(float v) { _building.PartialBuildingHandler.Rotation = v; }
        public void SetAdaptationValue(float v) { _building.PartialBuildingHandler.CurrentPartialValue = v; }
        public void SetShowingAdaptationProgress(bool v) { } public void SetAdaptationCompleted(bool v) { }
    }
    public sealed class Health { public float Hp = 50f, MaxHp = 100f; public void SetHp(float v) { Hp = v; } public void SetMaxHpWithoutIncrease(float v) { MaxHp = v; } }
    public sealed class Crate { public Resource ResourceID; public float Quantity, MaxQuantity; public Crate(Resource resource, float quantity, float maximum) { ResourceID = resource; Quantity = quantity; MaxQuantity = maximum; } }
    public sealed class Scavenge { public float _timeToScavenge, _timeLeftToScavenge, _discoverTime, _oneDiscoverTime; public List<Crate> ResourcesToFind = new List<Crate>(); public float TimeToScavenge { get { return _timeToScavenge; } } public float TimeLeftToScavenge { get { return _timeLeftToScavenge; } } }
    public sealed class CurrentScavengeBuilding
    {
        public int TryCalls;
        public Scavenge ScavengeWork;
        public bool TryInitializeScavengeWork(List<object> resources)
        { TryCalls++; ScavengeWork = new Scavenge(); return true; }
    }
    public interface ScavengeGroup { }
    public sealed class OverloadedScavengeBuilding
    {
        public int GroupCalls, TryCalls;
        public Scavenge ScavengeWork;
        public bool TryInitializeScavengeWork(ScavengeGroup group)
        { GroupCalls++; return false; }
        public bool TryInitializeScavengeWork(List<object> resources)
        { TryCalls++; ScavengeWork = new Scavenge(); return true; }
    }
    public sealed class LegacyScavengeBuilding
    {
        public int LegacyCalls;
        public Scavenge ScavengeWork;
        public void InitializeScavengeWork(List<object> resources)
        { LegacyCalls++; ScavengeWork = new Scavenge(); }
    }
    public class Store
    {
        public readonly Dictionary<Resource, float> _resources = new Dictionary<Resource, float> { { Resource.res_wood, 0f }, { Resource.res_metal, 0f } };
        public readonly Dictionary<Resource, int> _lr = new Dictionary<Resource, int>(); public int _capacity = 100, _usedCapacity; public Resource? FailBefore;
        public event Action<Store, Resource, float, AddReason> OnResourceAdded; public event Action OnResourcesUpdated;
        public Dictionary<Resource, float> Resources { get { return _resources; } } public Dictionary<Resource, int> LockedResources { get { return _lr; } } public int Capacity { get { return _capacity; } }
        public void AddCrates(Resource resource, int amount)
        { ForceAddResource(resource, amount, AddReason.None); }
        public virtual void ForceAddResource(Resource resource, float amount, AddReason reason)
        {
            if (FailBefore == resource) throw new InvalidOperationException("native write unavailable");
            _resources[resource] += amount; _usedCapacity += (int)amount;
            if (OnResourceAdded != null) OnResourceAdded(this, resource, amount, reason); if (OnResourcesUpdated != null) OnResourcesUpdated();
        }
    }
    public sealed class DerivedStore : Store
    { public int FinishedDeposits; public override void ForceAddResource(Resource resource, float amount, AddReason reason) { base.ForceAddResource(resource, amount, reason); FinishedDeposits++; } }
    public sealed class Building : MonoBehaviour
    {
        public string Id = "construction-city"; public Draft Draft { get; private set; } = new Draft();
        public Machine StateMachine; public Partial PartialBuildingHandler = new Partial(); public Material BuildingMaterialChanger;
        public Work BuildWork, ExtraAdaptationWork, CurrentWork; public Health Health = new Health(); public Scavenge ScavengeWork;
        public Store ResourcesContainer = new Store(), DropResourcesContainer = new Store();
        public int StartCalls, Refunded; public bool CleanupOnExit; public bool IsClaimedByPlayer { get { return !IsAbandoned; } } public bool IsNpcStructure { get { return false; } }
        public bool IsConstructing { get { return StateMachine.CurrentState.StateType == NativeState.Constructing; } }
        public bool IsExtraAdapting { get { return StateMachine.CurrentState.StateType == NativeState.ExtraAdapting; } }
        public bool IsAbandoned { get { return StateMachine.CurrentState.StateType == NativeState.Abandoned; } }
        public bool IsDone { get { return StateMachine.CurrentState.StateType == NativeState.Completed; } }
        public Building() { StateMachine = new Machine(this); BuildingMaterialChanger = new Material(this); }
        public string GetId() { return Id; } public void SetDraft(Draft draft) { Draft = draft; }
        public void Start(bool extra) { StateMachine.ChangeTo(extra ? NativeState.ExtraAdapting : NativeState.Constructing, false); }
        public void ShowProperInfoPanel() { } public void MarkAsClaimedByPlayer() { } public void MarkAsUnclaimedByPlayer() { }
        public void InitializeScavengeWork(List<object> resources) { ScavengeWork = new Scavenge(); }
    }
    public sealed class State { public NativeState StateType; }
    public sealed class Machine
    {
        private readonly Building _b; public State CurrentState = new State(); public Machine(Building b) { _b = b; }
        public void ChangeTo(NativeState state, bool silent = false)
        {
            if (_b.CleanupOnExit && CurrentState.StateType != state && _b.CurrentWork != null) _b.CurrentWork.RemoveAllWorkers();
            CurrentState.StateType = state;
            if (state == NativeState.Constructing || state == NativeState.ExtraAdapting)
            { _b.StartCalls++; Work w = new Work(_b, state == NativeState.ExtraAdapting); _b.CurrentWork = w; if (w.Extra) _b.ExtraAdaptationWork = w; else _b.BuildWork = w; }
            else _b.CurrentWork = null;
        }
    }
    public sealed class Work
    {
        public readonly Building Structure; public bool Extra; public int CancelCalls; public float ProgressValue, StartPartialValue, StartHealthDiff; private bool _isDone;
        private int _maxWorkers = 4, _initialMaxWorkers = 4, _priority = 5; private readonly List<object> _workers = new List<object>(); private readonly HashSet<object> _workersWorking = new HashSet<object>();
        public readonly Dictionary<Resource, int> Cost = new Dictionary<Resource, int> { { Resource.res_wood, 10 } };
        public readonly Dictionary<Resource, int> TotalCost = new Dictionary<Resource, int> { { Resource.res_wood, 10 } };
        public readonly Dictionary<Resource, int> UsedResources = new Dictionary<Resource, int>();
        public Work(Building b, bool extra) { Structure = b; Extra = extra; StartPartialValue = b.PartialBuildingHandler.CurrentPartialValue; }
        public float Progress { get { return ProgressValue; } } public bool IsDone { get { return _isDone; } }
        public int MaxWorkers { get { return _maxWorkers; } } public int InitialMaxWorkers { get { return _initialMaxWorkers; } } public int Priority { get { return _priority; } }
        public IReadOnlyList<object> Workers { get { return _workers; } } public int GetTiredWorkersCount() { return 0; } public object GetRelatedStructure() { return Structure; }
        public void SetProgress(float progress, bool silent) { ProgressValue = progress; }
        public void SetStartPartialValue(float value) { StartPartialValue = value; } public void SetStartHealthDiff(float value) { StartHealthDiff = value; }
        public void RemoveAllWorkers() { foreach (object worker in _workers) { var resident = worker as Resident; if (resident != null) resident.WorkModule.UnassignWork(false); } _workers.Clear(); _workersWorking.Clear(); }
        public void CancelWork() { CancelCalls++; if (Extra) { Structure.PartialBuildingHandler.CurrentPartialValue = StartPartialValue; Structure.PartialBuildingHandler.TargetValue = StartPartialValue; } foreach (var item in UsedResources) { (Extra ? Structure.ResourcesContainer : Structure.DropResourcesContainer).AddCrates(item.Key, item.Value); Structure.Refunded += item.Value; } UsedResources.Clear(); Structure.StateMachine.ChangeTo(Extra ? NativeState.Completed : NativeState.Abandoned, false); RemoveAllWorkers(); }
    }
    public sealed class Panel { public object _displayedWork; public Building Structure; }
}
