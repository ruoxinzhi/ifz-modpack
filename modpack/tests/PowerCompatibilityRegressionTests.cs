using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class PowerCompatibilityRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        var assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden);
        object oldAssemblyCount = assemblyCount.GetValue(null);
        var instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        var oldInstances = new Dictionary<object, object>();
        var oldTimes = new Dictionary<object, object>();
        foreach (DictionaryEntry pair in instances) oldInstances[pair.Key] = pair.Value;
        foreach (DictionaryEntry pair in times) oldTimes[pair.Key] = pair.Value;
        object oldSnapshot = typeof(NetStructureOrders).GetField("Snapshot", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        Func<bool> oldActive = NetPower.Active, oldGuest = NetPower.GuestMode;
        Func<bool> oldCanSend = NetPower.CanSend;
        Func<string> oldSeat = NetPower.MySeat;
        Action<NetPower.Intent> oldSubmit = NetPower.Submit;
        Action<NetMessage> oldPublish = NetPower.Publish;
        Action<string> oldSay = NetPower.Say;
        string oldOwner = NetCoop.CurrentOwner;
        var oldStructures = NetCoop.ExportStructureOwners();
        try
        {
            NetPower.Reset();
            types["PowerGridsController"] = typeof(PowerGridsController);
            types["MapEssentials.MapObjects.Electricity.ElectricController"] =
                typeof(MapEssentials.MapObjects.Electricity.ElectricController);
            types["Controllers.GatherableObjectContainer"] = typeof(Controllers.GatherableObjectContainer);
            types["PowerGridSerialized"] = typeof(PowerGridSerialized);
            types["StructureSerialized"] = typeof(StructureSerialized);
            types["SerializedStreetlight"] = typeof(SerializedStreetlight);
            types["Gameplay.ObjectOnMap.PlaceableObjectsController"] =
                typeof(Gameplay.ObjectOnMap.PlaceableObjectsController);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            var grids = new PowerGridsController();
            var electric = new MapEssentials.MapObjects.Electricity.ElectricController();
            var router = new Gameplay.ObjectOnMap.PlaceableObjectsController { ElectricController = electric };
            var streetlights = new Controllers.GatherableObjectContainer();
            Instances(instances, times, grids);
            Instances(instances, times, router);
            Instances(instances, times, streetlights);
            NetPower.Active = () => true; NetPower.GuestMode = () => false; NetPower.MySeat = () => "p1";
            NetCoop.Reset(); NetCoop.Enter("p1");

            var plant = new PowerBuilding { Id = "power-building" };
            plant.CurrentWork = new EnergyWork();
            plant.PowerPlantWork = new PowerPlantRuntimeWork();
            plant.Production = 18f;
            NetCoop.BindStructureKey(plant.Id, "p1");
            var poleA = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "pole-a" };
            var poleB = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "pole-b" };
            var consumer = new PowerBuilding { Id = "consumer" };
            NetCoop.BindStructureKey(poleA.Id, "p1"); NetCoop.BindStructureKey(poleB.Id, "p1");
            NetCoop.BindStructureKey(consumer.Id, "p1");
            var structures = new List<object> { plant, poleA, poleB, consumer };
            var nativeGrid = new PowerGridData { IsLocalConnection = true };
            nativeGrid.ConnectedElectricPoles.Add(poleA); nativeGrid.ConnectedElectricPoles.Add(poleB);
            nativeGrid.Providers.Add(new ProviderView { ProviderStructure = plant });
            nativeGrid.PotentialConsumers.Add(consumer);
            grids.PowerGrids.Add(nativeGrid);
            electric.Connections.Add(new MapEssentials.MapObjects.Electricity.ElectricConnection
            { PoleA = poleA, PoleB = poleB });
            typeof(NetStructureOrders).GetField("Snapshot", BindingFlags.Public | BindingFlags.Static)
                .SetValue(null, (Func<List<object>>)(() => structures));

            string error = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetEnergySource, Key = plant.Id, Value = "Fuel" });
            check("Power authority: the host changes an owned work's native energy source",
                error == null && plant.CurrentWork.SelectedEnergyType == EnergySourceType.Fuel,
                "error=" + error + " source=" + plant.CurrentWork.SelectedEnergyType);

            plant.LivingQuartersElectricityHandler = new LivingQuartersEnergy();
            error = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetEnergySource, Key = plant.Id, Value = "Electric", All = true });
            check("Power authority: shift-changing a building type also updates the new living-quarters energy handler",
                error == null && plant.CurrentWork.SelectedEnergyType == EnergySourceType.Electric
                    && plant.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType == EnergySourceType.Electric,
                "error=" + error + " work=" + plant.CurrentWork.SelectedEnergyType + " living="
                    + plant.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType);

            error = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetLivingEnergySource, Key = plant.Id, Value = "Fuel" });
            check("Power authority: the dedicated living-quarters control changes lighting without rewriting production power",
                error == null && plant.CurrentWork.SelectedEnergyType == EnergySourceType.Electric
                    && plant.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType == EnergySourceType.Fuel,
                "error=" + error + " work=" + plant.CurrentWork.SelectedEnergyType + " living="
                    + plant.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType);

            error = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetPowerPlantResource, Key = plant.Id, Value = "res_wood" });
            check("Power authority: a guest power-plant fuel choice executes on the host work",
                error == null && plant.PowerPlantWork.SelectedResourceType.ToString() == "res_wood",
                "error=" + error + " resource=" + plant.PowerPlantWork.SelectedResourceType);
            PowerPlantRouting(check, types, plant);

            plant.SetCurrentElectricityProduction(36f);
            plant.AssignedToPowerGrid = true;
            plant.CurrentElectricConsumption = 7f;
            NetMessage state = null;
            var baseline = new List<NetMessage>();
            foreach (object value in NetPower.BaselineStream())
            {
                NetMessage message = value as NetMessage;
                if (message != null) baseline.Add(message);
                if (message != null && message.Type == NetPower.StateMessage
                    && message.Payload.Length > 0 && message.Payload[0] == 1) state = state ?? message;
            }
            var guest = new PowerBuilding { Id = plant.Id };
            guest.CurrentWork = new EnergyWork();
            guest.PowerPlantWork = new PowerPlantRuntimeWork();
            guest.LivingQuartersElectricityHandler = new LivingQuartersEnergy();
            NetCoop.BindStructureKey(guest.Id, "p1");
            var guestPoleA = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = poleA.Id };
            var guestPoleB = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = poleB.Id };
            var guestConsumer = new PowerBuilding { Id = consumer.Id };
            NetCoop.BindStructureKey(guestPoleA.Id, "p1"); NetCoop.BindStructureKey(guestPoleB.Id, "p1");
            NetCoop.BindStructureKey(guestConsumer.Id, "p1");
            structures.Clear(); structures.AddRange(new object[] { guest, guestPoleA, guestPoleB, guestConsumer });
            NetPower.GuestMode = () => true;
            if (state != null) NetPower.Receive(state);
            check("Power mirror: current energy source, fuel, output, grid assignment and consumption reach the guest",
                state != null && guest.CurrentWork.SelectedEnergyType == EnergySourceType.Electric
                    && guest.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType == EnergySourceType.Fuel
                    && guest.PowerPlantWork.SelectedResourceType.ToString() == "res_wood"
                    && Math.Abs(guest.Production - 36f) < .001f && guest.AssignedToPowerGrid
                    && Math.Abs(guest.CurrentElectricConsumption - 7f) < .001f,
                "state=" + (state != null) + " source=" + guest.CurrentWork.SelectedEnergyType
                    + " resource=" + guest.PowerPlantWork.SelectedResourceType
                    + " production=" + guest.Production);

            var guestGrids = new PowerGridsController();
            var guestElectric = new MapEssentials.MapObjects.Electricity.ElectricController();
            var guestRouter = new Gameplay.ObjectOnMap.PlaceableObjectsController { ElectricController = guestElectric };
            Instances(instances, times, guestGrids); Instances(instances, times, guestRouter);
            int graphPackets = 0;
            foreach (NetMessage message in baseline)
            {
                if (message == null || message.Payload.Length == 0 || message.Payload[0] != 2) continue;
                NetPower.Receive(message); graphPackets++;
            }
            check("Power topology: a host grid and pole cable rebuild the guest's native-compatible graph",
                graphPackets > 0 && guestGrids.Restored != null && guestGrids.Restored.Count == 1
                    && guestGrids.Restored[0].ElectricPoleIds.Contains(poleA.Id)
                    && guestElectric.Connections.Count == 1,
                "packets=" + graphPackets + " grids=" + (guestGrids.Restored == null ? -1 : guestGrids.Restored.Count)
                    + " links=" + guestElectric.Connections.Count + " pending="
                    + (typeof(NetPower).GetField("_pendingGraph", Hidden).GetValue(null) != null)
                    + " last=" + ((IDictionary)typeof(NetPower).GetField("Last", Hidden).GetValue(null)).Count
                    + " why=" + typeof(NetPower).GetField("_graphFailure", Hidden).GetValue(null));

            NetPower.ResetTransport();
            guestGrids.Restored = null; structures.Remove(guest);
            guestGrids._gridsWithUpdateRoutine.Add(new PowerGridData());
            foreach (NetMessage message in baseline)
                if (message.Type == NetPower.StateMessage) NetPower.Receive(message);
            check("Power topology: rebuilding the same poles renews callbacks and forgets retired grid updates",
                guestGrids.LivePoleEvents.SetEquals(new[] { poleA.Id, poleB.Id })
                    && guestGrids._gridsWithUpdateRoutine.Count == 0,
                "events=" + guestGrids.LivePoleEvents.Count + " retired=" + guestGrids._gridsWithUpdateRoutine.Count);
            bool incomplete = typeof(NetPower).GetField("_pendingGraph", Hidden).GetValue(null) != null;
            check("Power topology: a hidden provider does not block the visible part of a guest power grid",
                incomplete && guestGrids.Restored != null && guestGrids.Restored.Count == 1
                    && guestGrids.Restored[0].Providers.Count == 0
                    && guestGrids.Restored[0].Consumers.Count == 1,
                "pending=" + incomplete + " grids=" + (guestGrids.Restored == null ? -1 : guestGrids.Restored.Count)
                    + " why=" + typeof(NetPower).GetField("_graphFailure", Hidden).GetValue(null));
            structures.Add(guest);

            NetPower.ResetTransport();
            structures.Remove(guestPoleB);
            foreach (NetMessage message in baseline) NetPower.Receive(message);
            int initialPoles = guestGrids.Restored[0].ElectricPoleIds.Count;
            structures.Add(guestPoleB);
            float beforePole = UnityEngine.Time.unscaledTime;
            try
            {
                UnityEngine.Time.unscaledTime += 2f;
                Instances(instances, times, guestGrids); Instances(instances, times, guestRouter);
                Instances(instances, times, streetlights);
                NetPower.Tick();
            }
            finally { UnityEngine.Time.unscaledTime = beforePole; }
            check("Power topology: a late pole recovers without any new power state",
                initialPoles == 1 && guestGrids.Restored[0].ElectricPoleIds.Count == 2
                && typeof(NetPower).GetField("_pendingGraph", Hidden).GetValue(null) == null,
                "before=" + initialPoles + " after=" + guestGrids.Restored[0].ElectricPoleIds.Count);

            NetPower.ResetTransport();
            var city = new IndexedCity();
            city.Index[731] = new PowerBuilding { Id = "731" };
            city.Index[912] = new PowerBuilding { Id = "912" };
            var indexedRouter = new IndexedRouter { BuildingsController = city, ElectricController = guestElectric };
            // The late-pole test rewound the clock. Rebind the grid at the current
            // time, as the bridge deliberately ignores entries from the future.
            Instances(instances, times, guestGrids);
            instances[guestRouter.GetType()] = indexedRouter;
            times[guestRouter.GetType()] = UnityEngine.Time.unscaledTime;
            guestGrids.Restored = null;
            NetPower.Receive(new NetMessage(NetMsg.PowerState, new NetWriter().U8(2).I32(1).U16(0).U16(1)
                .Text("{\"Grids\":[{\"Consumers\":[\"731\"]}],\"Links\":[]}").Build()));
            check("Power topology: native long-keyed city index resolves consumers without walking unrelated buildings",
                guestGrids.Restored != null && guestGrids.Restored.Count == 1
                && guestGrids.Restored[0].Consumers.Count == 1 && guestGrids.Restored[0].Consumers[0].Id == "731"
                && city.Reads == 0, "city walks=" + city.Reads + " why=" + typeof(NetPower).GetField("_graphFailure", Hidden).GetValue(null));
            city.Index[731].Production = 12f;
            NetPower.Receive(PowerStatePacket("731"));
            check("Power recovery: a city building can receive its first state before the ownership roster",
                city.Index[731].Production == 0f && city.Reads == 0,
                "output=" + city.Index[731].Production + " city walks=" + city.Reads);

            NetPower.GuestMode = () => false;
            structures.Clear(); structures.AddRange(new object[] { plant, poleA, poleB, consumer });
            Instances(instances, times, grids); Instances(instances, times, router);
            Instances(instances, times, streetlights);
            NetCoop.Enter("p0");
            EnergySourceType before = plant.CurrentWork.SelectedEnergyType;
            error = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetEnergySource, Key = plant.Id, Value = "Wood" });
            check("Power authority: another colony cannot change an owner's energy source",
                error != null && plant.CurrentWork.SelectedEnergyType == before,
                "error=" + error + " source=" + plant.CurrentWork.SelectedEnergyType);
            NetCoop.Enter("p1");

            MethodInfo factory = typeof(NetBuild).GetMethod("StructureFactory", Hidden);
            MethodInfo optional = factory == null ? null : factory.Invoke(null, new object[] { typeof(OptionalStructureController) }) as MethodInfo;
            check("Power build: current StructuresController.CreateStructure(draft, bool) keeps its optional flag explicit",
                optional != null && optional.GetParameters().Length == 2
                    && optional.GetParameters()[1].ParameterType == typeof(bool),
                "method=" + optional);

            NetCoop.Reset(); NetCoop.Enter("p1");
            streetlights.Streetlights.Clear();
            var streetlight = new Gameplay.ObjectOnMap.Streetlight { Id = 77 };
            streetlights.Streetlights.Add(streetlight);
            bool loadingBefore = Ifz.SaveHandler.LoadingData;
            try
            {
                Ifz.SaveHandler.LoadingData = true;
                bool passThrough = NetPower.StreetlightClaimPrefix(streetlight.StructureObject);
                check("Power streetlights: native save loading does not claim a light for the current player",
                    passThrough && NetCoop.IndexedStructureOwner("streetlight:77") == null,
                    "native=" + passThrough + " owner=" + NetCoop.IndexedStructureOwner("streetlight:77"));
            }
            finally { Ifz.SaveHandler.LoadingData = loadingBefore; }
            var reserved = new Gameplay.ObjectOnMap.Streetlight { Id = 78 };
            reserved.StructureObject.IsReservedForAreaWork = true;
            streetlights.Streetlights.Add(reserved);
            string reservedError = NetPower.Execute(new NetPower.Intent { Kind = NetPower.ClaimStreetlight, Key = "streetlight:78" });
            check("Power streetlights: a native area-work refusal leaves no ownership or success acknowledgement",
                reservedError != null && !reserved.StructureObject.IsClaimedByPlayer
                    && NetCoop.IndexedStructureOwner("streetlight:78") == null,
                "error=" + reservedError + " owner=" + NetCoop.IndexedStructureOwner("streetlight:78"));
            error = NetPower.Execute(new NetPower.Intent { Kind = NetPower.ClaimStreetlight, Key = "streetlight:77" });
            string invalidToggle = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetStreetlightEnabled, Key = "streetlight:77", Value = "unknown" });
            check("Power streetlights: malformed toggles cannot turn off a light",
                invalidToggle != null && streetlight.StructureObject.ElectricityEnabled,
                "error=" + invalidToggle + " enabled=" + streetlight.StructureObject.ElectricityEnabled);
            var areaWork = new Gameplay.ObjectOnMap.Streetlight { Id = 79, IsInAreaWork = true };
            areaWork.StructureObject.IsClaimedByPlayer = true;
            streetlights.Streetlights.Add(areaWork);
            NetCoop.BindStructureKey("streetlight:79", "p1");
            string bulkError = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetStreetlightEnabled, Key = "streetlight:77", Value = "0", All = true });
            check("Power streetlights: bulk switching skips a light reserved for area work",
                bulkError == null && areaWork.StructureObject.ElectricityEnabled,
                "error=" + bulkError + " reserved=" + areaWork.StructureObject.ElectricityEnabled);
            string enabledError = NetPower.Execute(new NetPower.Intent
            { Kind = NetPower.SetStreetlightEnabled, Key = "streetlight:77", Value = "0" });
            check("Power streetlights: claiming and toggling update the authoritative native streetlight",
                error == null && enabledError == null && streetlight.StructureObject.IsClaimedByPlayer
                    && !streetlight.StructureObject.ElectricityEnabled
                    && NetCoop.IndexedStructureOwner("streetlight:77") == "p1",
                "claim=" + error + " enabled=" + enabledError
                    + " owned=" + NetCoop.IndexedStructureOwner("streetlight:77"));

            NetPower.ResetTransport(); NetPower.GuestMode = () => true;
            var lamp = streetlight.StructureObject;
            lamp.Completed = false;
            NetPower.Receive(new NetMessage(NetMsg.PowerState, new NetWriter().U8(1).U8(1).Text("streetlight:77")
                .Text("p1").U8(0).U8(0).Text("").F32(0).Bool(true).F32(.01f).Bool(true).Bool(true).Bool(true).Build()));
            bool waited = !lamp.LightOn && lamp.CurrentElectricConsumption == 0;
            lamp.Completed = true;
            NetPower.StructureReady("streetlight:77");
            NetPower.Tick();
            bool lit = lamp.LightOn && lamp.CurrentElectricConsumption == .01f;
            NetPower.Receive(new NetMessage(NetMsg.PowerState, new NetWriter().U8(1).U8(1).Text("streetlight:77")
                .Text("p1").U8(0).U8(0).Text("").F32(0).Bool(false).F32(0).Bool(true).Bool(true).Bool(true).Build()));
            check("Power streetlights: guest waits for construction, then the native consumer lights and extinguishes the lamp",
                waited && lit && !lamp.LightOn && !lamp.AssignedToPowerGrid && lamp.CurrentElectricConsumption == 0,
                "wait=" + waited + " lit=" + lit + " final=" + lamp.LightOn);

            NetPower.Reset(); NetCoop.Reset(); NetCoop.Enter("p1");
            NetPower.GuestMode = () => true; structures.Clear();
            var assembling = new PowerBuilding { Id = plant.Id };
            structures.Add(assembling); structures.Add(consumer);
            var pending = (IDictionary)typeof(NetPower).GetField("PendingStates", Hidden).GetValue(null);
            var applied = (IDictionary)typeof(NetPower).GetField("Last", Hidden).GetValue(null);
            float loadStart = UnityEngine.Time.unscaledTime;
            try
            {
                NetPower.Receive(state);
                bool waitingForWork = pending.Contains(plant.Id) && !applied.Contains(plant.Id);
                assembling.CurrentWork = new EnergyWork();
                UnityEngine.Time.unscaledTime += 2f; NetPower.Tick();
                bool waitingForPlant = pending.Contains(plant.Id) && !applied.Contains(plant.Id);
                assembling.PowerPlantWork = new PowerPlantRuntimeWork();
                UnityEngine.Time.unscaledTime += 2f; NetPower.Tick();
                bool waitingForLights = pending.Contains(plant.Id) && !applied.Contains(plant.Id);
                assembling.LivingQuartersElectricityHandler = new LivingQuartersEnergy();
                UnityEngine.Time.unscaledTime += 2f; NetPower.Tick();
                check("Power recovery: a building shell waits for native work, plant and lighting without a resend",
                    waitingForWork && waitingForPlant && waitingForLights && !pending.Contains(plant.Id)
                    && applied.Contains(plant.Id) && assembling.Production == 36f
                    && assembling.CurrentWork.SelectedEnergyType == EnergySourceType.Electric
                    && assembling.PowerPlantWork.SelectedResourceType == PowerResourceID.res_wood
                    && assembling.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType == EnergySourceType.Fuel,
                    "wait=" + waitingForWork + "/" + waitingForPlant + "/" + waitingForLights
                    + " output=" + assembling.Production + " fuel=" + assembling.PowerPlantWork.SelectedResourceType);
            }
            finally { UnityEngine.Time.unscaledTime = loadStart; }
            NetPower.ResetTransport(); structures.Clear();
            var deferred = new List<string>();
            for (int i = 0; i < 40; i++) deferred.Add("deferred-" + i);
            NetPower.Receive(PowerStatePacket(deferred.GetRange(0, 24).ToArray()));
            NetPower.Receive(PowerStatePacket(deferred.GetRange(24, 16).ToArray()));
            int pendingBefore = ((IDictionary)typeof(NetPower).GetField("PendingStates", Hidden)
                .GetValue(null)).Count;
            foreach (string id in deferred)
            {
                var item = new PowerBuilding { Id = id, CurrentWork = new EnergyWork() };
                NetCoop.BindStructureKey(id, "p1"); structures.Add(item);
            }
            float pendingOldTime = UnityEngine.Time.unscaledTime;
            float pendingOldDelta = UnityEngine.Time.unscaledDeltaTime;
            int firstBudget, immediateBudget, recoveredBudget;
            try
            {
                UnityEngine.Time.unscaledTime = pendingOldTime + .25f; UnityEngine.Time.unscaledDeltaTime = .25f;
                NetPower.Tick();
                firstBudget = ((IDictionary)typeof(NetPower).GetField("Last", Hidden).GetValue(null)).Count;
                NetPower.Tick();
                immediateBudget = ((IDictionary)typeof(NetPower).GetField("Last", Hidden).GetValue(null)).Count;
                UnityEngine.Time.unscaledTime += .25f;
                NetPower.Tick();
                recoveredBudget = ((IDictionary)typeof(NetPower).GetField("Last", Hidden).GetValue(null)).Count;
            }
            finally
            {
                UnityEngine.Time.unscaledTime = pendingOldTime;
                UnityEngine.Time.unscaledDeltaTime = pendingOldDelta;
            }
            check("Power recovery: delayed states apply in bounded batches with a retry delay between sweeps",
                pendingBefore == 40 && firstBudget == 32 && immediateBudget == 32 && recoveredBudget == 40,
                "pending=" + pendingBefore + " first=" + firstBudget + " immediate=" + immediateBudget
                    + " recovered=" + recoveredBudget);

            NetPower.ResetTransport(); structures.Clear();
            var blocked = new PowerBuilding { Id = "blocked", Production = 8f, RefuseOutput = true };
            var ready = new PowerBuilding { Id = "ready", Production = 9f };
            NetPower.Receive(PowerStatePacket("blocked", "ready", "gone"));
            structures.Add(blocked); structures.Add(ready);
            NetPower.Receive(new NetMessage(NetMsg.PowerState, new NetWriter().U8(4).Text("gone").Build()));
            int earlyAttempts;
            try
            {
                UnityEngine.Time.unscaledTime = pendingOldTime + .25f; NetPower.Tick();
                UnityEngine.Time.unscaledTime += .01f; NetPower.Tick();
                earlyAttempts = blocked.OutputAttempts;
                for (int i = 0; i < 6; i++) { UnityEngine.Time.unscaledTime += 2f; NetPower.Tick(); }
            }
            finally { UnityEngine.Time.unscaledTime = pendingOldTime; }
            check("Power recovery: native faults back off and retire without starving ready or reviving removed buildings",
                earlyAttempts == 1 && blocked.OutputAttempts == 3 && ready.Production == 0f && pending.Count == 0,
                "early=" + earlyAttempts + " attempts=" + blocked.OutputAttempts + " pending=" + pending.Count);

            NetPower.ResetTransport(); structures.Clear();
            NetPower.Receive(PowerStatePacket("latest"));
            var latest = new PowerBuilding { Id = "latest" }; structures.Add(latest);
            NetPower.Receive(new NetMessage(NetMsg.PowerState, new NetWriter().U8(1).U8(1).Text("latest")
                .Text("p1").U8(0).U8(0).Text("").F32(17f).Bool(false).F32(0).Bool(false).Bool(false).Bool(false).Build()));
            NetPower.Tick();
            check("Power recovery: an older pending state cannot overwrite a newer sample",
                latest.Production == 17f && pending.Count == 0, "output=" + latest.Production + " pending=" + pending.Count);

            NetPower.ResetTransport(); structures.Clear();
            int lookups = 0, waiting, afterIdle;
            NetStructureOrders.Snapshot = () => { lookups++; return structures; };
            var delayed = new PowerBuilding { Id = "streaming", Production = 3f };
            try
            {
                UnityEngine.Time.unscaledTime = 100f;
                NetPower.Receive(PowerStatePacket(delayed.Id));
                for (int i = 0; i < 18; i++) { UnityEngine.Time.unscaledTime += 5f; NetPower.Tick(); }
                waiting = lookups;
                for (int i = 0; i < 6; i++) { UnityEngine.Time.unscaledTime += 5f; NetPower.Tick(); }
                afterIdle = lookups;
                structures.Add(delayed);
                NetPower.StructureReady(delayed.Id);
                UnityEngine.Time.unscaledTime += .25f; NetPower.Tick();
            }
            finally
            {
                UnityEngine.Time.unscaledTime = pendingOldTime;
                NetStructureOrders.Snapshot = () => structures;
            }
            check("Power recovery: missing native buildings stop polling until construction wakes the latest sample",
                waiting <= 12 && waiting == afterIdle && delayed.Production == 0f && pending.Count == 0,
                "before=" + waiting + " afterIdle=" + afterIdle + " pending=" + pending.Count);

            NetPower.ResetTransport(); structures.Clear();
            bool capped = false;
            try
            {
                for (int i = 0; i <= 16384; i += 24)
                {
                    var keys = new string[24];
                    for (int n = 0; n < keys.Length; n++) keys[n] = "missing-" + (i + n);
                    NetPower.Receive(PowerStatePacket(keys));
                }
            }
            catch (InvalidOperationException) { capped = true; }
            int queued = pending.Count;
            NetPower.Receive(new NetMessage(NetMsg.PowerState, new byte[] { 0 }));
            check("Power recovery: queue overflow rejects the whole batch and a new baseline clears retries",
                capped && queued == 16368 && pending.Count == 0, "capped=" + capped + " queued=" + queued);

            NetPower.Reset(); NetStructureOrders.Reset(); NetCoop.Reset(); NetCoop.Enter("p1");
            NetPower.GuestMode = () => false; structures.Clear();
            var largeGrids = new PowerGridsController();
            var largeElectric = new MapEssentials.MapObjects.Electricity.ElectricController();
            var largeRouter = new Gameplay.ObjectOnMap.PlaceableObjectsController { ElectricController = largeElectric };
            Instances(instances, times, largeGrids); Instances(instances, times, largeRouter);
            var largeGrid = new PowerGridData { IsLocalConnection = true };
            largeGrids.PowerGrids.Add(largeGrid);
            MapEssentials.MapObjects.Electricity.ElectricPole previousPole = null;
            for (int i = 0; i < 100; i++)
            {
                var pole = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "bulk-pole-" + i };
                NetCoop.BindStructureKey(pole.Id, "p1"); structures.Add(pole);
                largeGrid.ConnectedElectricPoles.Add(pole);
                if (previousPole != null)
                    largeElectric.Connections.Add(new MapEssentials.MapObjects.Electricity.ElectricConnection
                    { PoleA = previousPole, PoleB = pole });
                previousPole = pole;
            }
            var baselinePower = new List<NetMessage>();
            foreach (object value in NetPower.BaselineStream())
                if (value is NetMessage power) baselinePower.Add(power);
            long baselineGraphBytes = GraphBytes(baselinePower);
            var deltaPower = new List<NetMessage>();
            var removedPower = new List<NetMessage>();
            NetPower.Publish = delegate(NetMessage message) { deltaPower.Add(message); };
            float graphOldTime = UnityEngine.Time.unscaledTime, graphOldDelta = UnityEngine.Time.unscaledDeltaTime;
            long idleGraphBytes, changedGraphBytes;
            try
            {
                UnityEngine.Time.unscaledTime = 200f; UnityEngine.Time.unscaledDeltaTime = .25f;
                times[typeof(PowerGridsController)] = 200f;
                times[typeof(Gameplay.ObjectOnMap.PlaceableObjectsController)] = 200f;
                NetPower.Tick();
                idleGraphBytes = GraphBytes(deltaPower); deltaPower.Clear();
                var added = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "bulk-pole-100" };
                NetCoop.BindStructureKey(added.Id, "p1"); structures.Add(added);
                largeGrid.ConnectedElectricPoles.Add(added);
                largeElectric.Connections.Add(new MapEssentials.MapObjects.Electricity.ElectricConnection
                { PoleA = previousPole, PoleB = added });
                UnityEngine.Time.unscaledTime += 1.25f;
                times[typeof(PowerGridsController)] = UnityEngine.Time.unscaledTime;
                times[typeof(Gameplay.ObjectOnMap.PlaceableObjectsController)] = UnityEngine.Time.unscaledTime;
                NetPower.Tick();
                changedGraphBytes = GraphBytes(deltaPower);
                NetPower.Publish = removedPower.Add;
                largeGrid.ConnectedElectricPoles.Remove(added);
                largeElectric.Connections.RemoveAt(largeElectric.Connections.Count - 1);
                UnityEngine.Time.unscaledTime += 1.25f;
                Instances(instances, times, largeGrids); Instances(instances, times, largeRouter);
                NetPower.Tick();
            }
            finally
            {
                UnityEngine.Time.unscaledTime = graphOldTime;
                UnityEngine.Time.unscaledDeltaTime = graphOldDelta;
            }
            check("Power topology bandwidth: an idle grid sends nothing and one added pole sends a small delta",
                baselineGraphBytes > 0 && idleGraphBytes == 0 && changedGraphBytes > 0
                    && changedGraphBytes * 4 < baselineGraphBytes,
                "baseline=" + baselineGraphBytes + " idle=" + idleGraphBytes
                    + " changed=" + changedGraphBytes);

            NetPower.ResetTransport(); NetPower.GuestMode = () => true;
            var replicaGrids = new PowerGridsController();
            var replicaElectric = new MapEssentials.MapObjects.Electricity.ElectricController();
            Instances(instances, times, replicaGrids);
            Instances(instances, times, new Gameplay.ObjectOnMap.PlaceableObjectsController { ElectricController = replicaElectric });
            foreach (var packet in baselinePower) NetPower.Receive(packet);
            foreach (var packet in deltaPower) NetPower.Receive(packet);
            bool addedRestored = replicaGrids.Restored.Count == 1
                && replicaGrids.Restored[0].ElectricPoleIds.Count == 101
                && replicaGrids.Restored[0].ElectricPoleIds.Contains("bulk-pole-100") && replicaElectric.Connections.Count == 100;
            bool replayRejected = false;
            try { foreach (var packet in deltaPower) NetPower.Receive(packet); }
            catch (InvalidOperationException) { replayRejected = true; }
            foreach (var packet in removedPower) NetPower.Receive(packet);
            check("Power topology: guest applies insertion and removal against the right baseline and rejects a replay",
                addedRestored && replayRejected && replicaGrids.Restored[0].ElectricPoleIds.Count == 100
                && !replicaGrids.Restored[0].ElectricPoleIds.Contains("bulk-pole-100") && replicaElectric.Connections.Count == 99
                && GraphBytes(removedPower) > 0 && GraphBytes(removedPower) * 4 < baselineGraphBytes,
                "added=" + addedRestored + " replayRejected=" + replayRejected + " links=" + replicaElectric.Connections.Count);

            NetPower.ResetTransport();
            bool withoutBase = false, mixed = false, unfinished = false;
            try { foreach (var packet in deltaPower) NetPower.Receive(packet); }
            catch (InvalidOperationException) { withoutBase = true; }
            var part = new NetMessage(NetMsg.PowerState, new NetWriter().U8(2).I32(1).U16(0).U16(2).Text("{").Build());
            NetPower.Receive(part);
            try { NetPower.Receive(new NetMessage(NetMsg.PowerState, new NetWriter().U8(5).I32(1).U16(1).U16(2).Text("}").Build())); }
            catch (InvalidOperationException) { mixed = true; }
            try { NetPower.Receive(new NetMessage(NetMsg.PowerState, new byte[] { 3 })); }
            catch (InvalidOperationException) { unfinished = true; }
            check("Power topology: a missing base, mixed fragments and an unfinished baseline are rejected",
                withoutBase && mixed && unfinished, "noBase=" + withoutBase + " mixed=" + mixed + " unfinished=" + unfinished);

            NetPower.Reset(); NetStructureOrders.Reset(); NetCoop.Reset(); NetCoop.Enter("p1");
            NetPower.GuestMode = () => false;
            structures.Clear();
            for (int i = 0; i < 300; i++)
            {
                var item = new PowerBuilding { Id = "bulk-" + i, CurrentWork = new EnergyWork() };
                NetCoop.BindStructureKey(item.Id, "p1"); structures.Add(item);
            }
            int published = 0; NetPower.Publish = delegate { published++; };
            float oldDelta = UnityEngine.Time.unscaledDeltaTime, oldTime = UnityEngine.Time.unscaledTime;
            int mirrored;
            try
            {
                UnityEngine.Time.unscaledDeltaTime = .25f; UnityEngine.Time.unscaledTime = 50f;
                NetPower.Tick();
                mirrored = ((IDictionary)typeof(NetPower).GetField("Last", Hidden).GetValue(null)).Count;
            }
            finally
            {
                UnityEngine.Time.unscaledDeltaTime = oldDelta; UnityEngine.Time.unscaledTime = oldTime;
            }
            check("Power scale: one host tick mirrors at most 256 structures and publishes in bounded batches",
                mirrored == 256 && published > 0 && published <= 12,
                "mirrored=" + mirrored + " packets=" + published);
        }
        finally
        {
            NetPower.Reset();
            NetPower.Active = oldActive; NetPower.GuestMode = oldGuest; NetPower.CanSend = oldCanSend;
            NetPower.MySeat = oldSeat; NetPower.Submit = oldSubmit; NetPower.Publish = oldPublish; NetPower.Say = oldSay;
            NetCoop.Reset(); NetCoop.ImportStructureOwners(oldStructures); NetCoop.Enter(oldOwner);
            typeof(NetStructureOrders).GetField("Snapshot", BindingFlags.Public | BindingFlags.Static).SetValue(null, oldSnapshot);
            types.Clear(); foreach (var pair in oldTypes) types[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, oldAssemblyCount);
            instances.Clear(); foreach (var pair in oldInstances) instances[pair.Key] = pair.Value;
            times.Clear(); foreach (var pair in oldTimes) times[pair.Key] = pair.Value;
        }
    }

    private static void Instances(IDictionary instances, IDictionary times, object controller)
    {
        instances[controller.GetType()] = controller;
        times[controller.GetType()] = UnityEngine.Time.unscaledTime;
    }

    private static void PowerPlantRouting(Action<string, bool, string> check, Dictionary<string, Type> types, PowerBuilding plant)
    {
        var oldHooks = new HashSet<string>(HarmonyLib.Harmony.Active);
        int oldPatches = HarmonyLib.Harmony.PatchCalls, oldUnpatches = HarmonyLib.Harmony.UnpatchCalls;
        const string workType = "Gameplay.Production.PowerPlantWork";
        const string panelType = "UI.InfoPanels.NestedUIElements.PowerPlantPanel";
        bool hadWork = types.TryGetValue(workType, out Type oldWork);
        bool hadPanel = types.TryGetValue(panelType, out Type oldPanel);
        var oldSend = NetPower.CanSend;
        var oldSubmit = NetPower.Submit;
        var oldGuest = NetPower.GuestMode;
        try
        {
            types[workType] = typeof(PowerPlantRuntimeWork);
            types[panelType] = typeof(PlantPanel);
            NetPower.Install();
            bool panelHook = HarmonyLib.Harmony.Active.Contains("ifz.modpack.power|" + typeof(PlantPanel).FullName
                + ".SelectResource|True|False");
            bool workHook = HarmonyLib.Harmony.Active.Contains("ifz.modpack.power|" + typeof(PowerPlantRuntimeWork).FullName
                + ".SetSelectedResourceType|True|False");
            int submissions = 0;
            NetPower.CanSend = () => true; NetPower.GuestMode = () => true;
            NetPower.Submit = op => { if (op.Key == plant.Id && op.Value == "res_fuel") submissions++; };
            var panel = new PlantPanel { _building = plant };
            bool intercepted = !NetPower.PowerPlantResourcePrefix(panel, PowerResourceID.res_fuel);
            NetPower.GuestMode = () => false;
            string rejected = NetPower.Execute(new NetPower.Intent
                { Kind = NetPower.SetPowerPlantResource, Key = plant.Id, Value = "res_fuel" });
            check("Power authority: only UI fuel selection is intercepted, native replay and save loading do not reenter",
                panelHook && !workHook && intercepted && submissions == 1 && rejected != null
                && plant.PowerPlantWork.SelectedResourceType == PowerResourceID.res_wood,
                "ui=" + panelHook + " work=" + workHook + " submissions=" + submissions + " rejection=" + rejected);
            int updates = plant.CurrentWork.ForcedUpdates;
            string fuel = NetPower.Execute(new NetPower.Intent
                { Kind = NetPower.SetPowerPlantResource, Key = plant.Id, Value = "999" });
            string work = NetPower.Execute(new NetPower.Intent
                { Kind = NetPower.SetEnergySource, Key = plant.Id, Value = "999" });
            string living = NetPower.Execute(new NetPower.Intent
                { Kind = NetPower.SetLivingEnergySource, Key = plant.Id, Value = "999" });
            check("Power authority: unknown fuel and energy values leave production and lighting unchanged",
                fuel != null && work != null && living != null && plant.CurrentWork.ForcedUpdates == updates
                && plant.PowerPlantWork.SelectedResourceType == PowerResourceID.res_wood
                && plant.CurrentWork.SelectedEnergyType == EnergySourceType.Electric
                && plant.LivingQuartersElectricityHandler.LivingQuartersEnergySourceType == EnergySourceType.Fuel,
                "fuel=" + fuel + " work=" + work + " living=" + living);
        }
        finally
        {
            if (hadWork) types[workType] = oldWork; else types.Remove(workType);
            if (hadPanel) types[panelType] = oldPanel; else types.Remove(panelType);
            HarmonyLib.Harmony.PatchCalls = oldPatches; HarmonyLib.Harmony.UnpatchCalls = oldUnpatches;
            HarmonyLib.Harmony.Active.Clear(); HarmonyLib.Harmony.Active.UnionWith(oldHooks);
            NetPower.CanSend = oldSend; NetPower.Submit = oldSubmit; NetPower.GuestMode = oldGuest;
        }
    }

    private static NetMessage PowerStatePacket(params string[] keys)
    {
        Type stateType = typeof(NetPower).GetNestedType("State", System.Reflection.BindingFlags.NonPublic);
        MethodInfo encode = typeof(NetPower).GetMethod("EncodeState", Hidden);
        MethodInfo packet = typeof(NetPower).GetMethod("Packet", Hidden);
        var bodies = new List<byte[]>();
        foreach (string key in keys)
        {
            object state = Activator.CreateInstance(stateType, true);
            stateType.GetField("Key").SetValue(state, key);
            stateType.GetField("Owner").SetValue(state, "p1");
            stateType.GetField("Energy").SetValue(state, -1);
            stateType.GetField("LivingEnergy").SetValue(state, -1);
            stateType.GetField("Resource").SetValue(state, "");
            bodies.Add((byte[])encode.Invoke(null, new[] { state }));
        }
        return (NetMessage)packet.Invoke(null, new object[] { bodies });
    }

    private static long GraphBytes(IEnumerable<NetMessage> messages)
    {
        long bytes = 0;
        foreach (NetMessage message in messages)
        {
            if (message == null || message.Type != NetPower.StateMessage
                || message.Payload == null || message.Payload.Length == 0) continue;
            byte marker = message.Payload[0];
            if (marker == 2 || marker >= 5 && marker <= 9) bytes += message.Payload.Length;
        }
        return bytes;
    }

    public enum PowerResourceID { None, res_wood, res_fuel }
    private sealed class IndexedRouter
    {
        public IndexedCity BuildingsController;
        public object ElectricController;
    }
    private sealed class IndexedCity
    {
        public int Reads;
        public readonly Dictionary<long, PowerBuilding> Index = new Dictionary<long, PowerBuilding>();
        public IReadOnlyDictionary<long, PowerBuilding> BuildingsToId { get { return Index; } }
        public IEnumerable Objects { get { Reads++; return Index.Values; } }
    }
    public sealed class EnergyWork
    {
        public EnergySourceType SelectedEnergyType { get; set; } = EnergySourceType.NoneEnergy;
        public int ForcedUpdates;
        public void MarkToForceUpdateWithNewEnergyType() { ForcedUpdates++; }
    }
    public sealed class PowerPlantRuntimeWork
    {
        public PowerResourceID SelectedResourceType { get; private set; } = PowerResourceID.None;
        public void SetSelectedResourceType(PowerResourceID resource)
        { if (resource != PowerResourceID.res_fuel) SelectedResourceType = resource; }
    }
    private sealed class PlantPanel
    {
        public PowerBuilding _building;
        private void SelectResource(PowerResourceID resource) { _building.PowerPlantWork.SetSelectedResourceType(resource); }
    }
    public sealed class LivingQuartersEnergy
    {
        public EnergySourceType LivingQuartersEnergySourceType { get; private set; } = EnergySourceType.NoneEnergy;
        public void SetLivingQuartersEnergySourceType(EnergySourceType value)
        { LivingQuartersEnergySourceType = value; }
    }
    public sealed class PowerBuilding : UnityEngine.Object
    {
        public string Id = "";
        public EnergyWork CurrentWork;
        public PowerPlantRuntimeWork PowerPlantWork;
        public LivingQuartersEnergy LivingQuartersElectricityHandler;
        public float Production;
        public bool AssignedToPowerGrid;
        public float CurrentElectricConsumption;
        public string GetId() { return Id; }
        public float GetCurrentElectricProduction() { return Production; }
        public bool RefuseOutput;
        public int OutputAttempts;
        public void SetCurrentElectricityProduction(float value)
        {
            OutputAttempts++;
            if (RefuseOutput) throw new InvalidOperationException("provider not ready");
            Production = value;
        }
        public void SetAssignedToPowerGrid(bool value) { AssignedToPowerGrid = value; }
        public void SetCurrentElectricConsumption(float value) { CurrentElectricConsumption = value; }
    }
    public sealed class OptionalStructureController
    {
        public PowerBuilding CreateStructure(object draft) { return new PowerBuilding(); }
        public PowerBuilding CreateStructure(object draft, bool generated) { return new PowerBuilding(); }
    }
}

public enum EnergySourceType { NoneEnergy, Electric, Wood, Fuel }

public sealed class ProviderView
{
    public object ProviderStructure;
}

public sealed class PowerGridData
{
    public bool IsLocalConnection { get; set; }
    public readonly List<object> ConnectedElectricPoles = new List<object>();
    public readonly List<object> Providers = new List<object>();
    public readonly List<object> PotentialConsumers = new List<object>();
}

public sealed class StructureSerialized
{
    public string Id { get; private set; }
    public Type Type { get; private set; }
    public StructureSerialized(string id, Type type) { Id = id; Type = type; }
}

public sealed class PowerGridSerialized
{
    public bool IsLocalConnection { get; private set; }
    public List<string> ElectricPoleIds { get; private set; } = new List<string>();
    public List<StructureSerialized> Providers { get; private set; } = new List<StructureSerialized>();
    public List<StructureSerialized> Consumers { get; private set; } = new List<StructureSerialized>();
}

public sealed class SerializedStreetlight
{
    public long Id { get; private set; }
    public bool ElectricityEnabled { get; private set; }
    public SerializedStreetlight(long id, bool enabled) { Id = id; ElectricityEnabled = enabled; }
}

public sealed class PowerGridsController
{
    public readonly List<PowerGridData> PowerGrids = new List<PowerGridData>();
    private readonly HashSet<string> _subscribedElectricPoles = new HashSet<string>();
    public readonly HashSet<PowerGridData> _gridsWithUpdateRoutine = new HashSet<PowerGridData>();
    public readonly HashSet<string> LivePoleEvents = new HashSet<string>();
    public List<PowerGridSerialized> Restored;
    private void UnsubscribeElectricPoleEvents(string id) { LivePoleEvents.Remove(id); }
    public void RestorePowerGrids(IReadOnlyList<PowerGridSerialized> grids,
        IReadOnlyList<SerializedStreetlight> streetlights)
    {
        Restored = new List<PowerGridSerialized>(grids);
        foreach (PowerGridSerialized grid in grids)
            foreach (string id in grid.ElectricPoleIds)
                if (_subscribedElectricPoles.Add(id)) LivePoleEvents.Add(id);
    }
}

namespace MapEssentials.MapObjects.Electricity
{
    public sealed class ElectricController
    {
        public readonly List<object> Connections = new List<object>();
        public object ConnectPolesAndUpdateCables(object a, object b)
        {
            var link = new ElectricConnection { PoleA = a, PoleB = b };
            Connections.Add(link); return link;
        }
        public bool TryConnectConsumerAndUpdateCables(object pole, object consumer)
        {
            Connections.Add(new ElectricConnection { PoleA = pole, Consumer = consumer });
            return true;
        }
    }
    public sealed class ElectricPole : UnityEngine.Object
    {
        public string Id = "";
        public string GetId() { return Id; }
    }
    public sealed class ElectricConnection : UnityEngine.Object
    {
        public object PoleA, PoleB, Consumer;
    }
}

namespace Controllers
{
    public sealed class GatherableObjectContainer
    {
        public readonly List<object> Streetlights = new List<object>();
    }
}

public interface IElectricConsumer
{
    void SetCurrentElectricConsumption(float value);
    void SetAssignedToPowerGrid(bool value);
}

namespace Gameplay.ObjectOnMap
{
    public sealed class Streetlight : UnityEngine.Object
    {
        public long Id;
        public bool IsInAreaWork;
        public readonly StreetlightStructure StructureObject = new StreetlightStructure();
        public Streetlight() { StructureObject._streetlight = this; }
    }
    public sealed class StreetlightStructure : UnityEngine.Object, IElectricConsumer
    {
        internal Streetlight _streetlight;
        public bool IsClaimedByPlayer;
        public bool IsDeconstructing, IsReservedForAreaWork, LightOn;
        public bool Completed = true;
        public bool ElectricityEnabled = true;
        public bool AssignedToPowerGrid;
        public float CurrentElectricConsumption;
        public void MarkAsClaimedByPlayer() { if (!IsReservedForAreaWork) IsClaimedByPlayer = true; }
        public void SetElectricityEnabled(bool value) { ElectricityEnabled = value; }
        public void SetAssignedToPowerGrid(bool value) { AssignedToPowerGrid = value; }
        public void SetCurrentElectricConsumption(float value) { CurrentElectricConsumption = value; }
        void IElectricConsumer.SetCurrentElectricConsumption(float value)
        {
            SetCurrentElectricConsumption(Completed ? value : 0f);
            LightOn = CurrentElectricConsumption > 0;
        }
        void IElectricConsumer.SetAssignedToPowerGrid(bool value)
        {
            SetAssignedToPowerGrid(value);
            if (!value) ((IElectricConsumer)this).SetCurrentElectricConsumption(0);
        }
    }
}
