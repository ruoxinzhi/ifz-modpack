using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;

internal static class Program
{
    private static void CheckSimulationClock(Assembly game, Assembly mod)
    {
        Type timer = game.GetType("Controllers.Time.TimeController", true);
        var tick = timer.GetMethod("CustomUpdate", Type.EmptyTypes);
        var write = timer.GetProperty("GameplayDeltaTime").GetSetMethod(true);
        var source = PatchProcessor.GetOriginalInstructions(tick, out _);
        int index = source.FindIndex(step => step.Calls(write));
        var clock = mod.GetType("IFZ.ModPack.NetClock", true);
        var patch = clock.GetMethod("ClockSteps", BindingFlags.NonPublic | BindingFlags.Static);
        var adjust = clock.GetMethod("AdjustGuestDelta");
        if (patch == null || index < 2 || adjust?.ReturnType != typeof(float))
            throw new InvalidDataException("missing guest simulation step hook");
        List<CodeInstruction> Rewrite(List<CodeInstruction> input) =>
            ((IEnumerable<CodeInstruction>)patch.Invoke(null, new object[] { input, tick })).ToList();
        var result = Rewrite(source);
        int day = source.FindIndex(i => i.Calls(timer.GetProperty("CurrentDayGameplaySeconds").GetGetMethod())) + 3;
        if (result.Count != source.Count + 2 || !result[index].Calls(adjust)
            || !result[day].Calls(clock.GetMethod("AdjustDayDelta"))
            || !result.Where((step, i) => i != index && i != day).SequenceEqual(source)
            || !Rewrite(result).SequenceEqual(result))
            throw new InvalidDataException("guest clock changed native instructions or duplicated the simulation step");
        var changed = new List<CodeInstruction>(source);
        changed.RemoveAt(index - 1);
        if (!Rewrite(changed).SequenceEqual(changed))
            throw new InvalidDataException("guest clock must leave an unknown native delta expression alone");
        var set = timer.GetMethod("SetCurrentDayGts", BindingFlags.NonPublic | BindingFlags.Static);
        if (timer.GetProperty("GameplayTime")?.PropertyType != typeof(float)
            || timer.GetProperty("CurrentDayGameplaySeconds")?.PropertyType != typeof(float)
            || timer.GetProperty("DayLengthInSeconds")?.PropertyType != typeof(int)
            || set == null || set.ReturnType != typeof(void) || set.GetParameters().Single().ParameterType != typeof(float))
            throw new InvalidDataException("native day clock contract changed");
        Console.WriteLine("PASS native simulation step: one simulation and one calendar correction, original instructions retained");

        var update = game.GetType("GameManager", true).GetMethod("Update", Type.EmptyTypes);
        var body = PatchProcessor.GetOriginalInstructions(update, out _);
        var simulator = game.GetType("Gameplay.Units.Movements.MovementSimulator");
        int first = simulator == null ? body.FindIndex(i => i.Calls(tick))
            : body.FindIndex(i => i.Calls(simulator.GetMethod("RequestUpdate", Type.EmptyTypes)));
        int time = body.FindIndex(i => i.Calls(tick));
        var transform = clock.GetMethod("SimulationInput", BindingFlags.NonPublic | BindingFlags.Static);
        var network = mod.GetType("IFZ.ModPack.NetPatches", true);
        var before = network.GetMethod("BeforeSimulation", Type.EmptyTypes);
        var after = network.GetMethod("AfterSimulationClock", Type.EmptyTypes);
        if (first < 3 || time < first || !body[first-3].Calls(game.GetType("ApplicationUtility", true).GetMethod("LogLowFps"))
            || transform == null || before == null || after == null)
            throw new InvalidDataException($"missing native input window (first={first}, time={time})");
        List<CodeInstruction> Window(List<CodeInstruction> input) =>
            ((IEnumerable<CodeInstruction>)transform.Invoke(null, new object[] { input })).ToList();
        var patched = Window(body);
        if (patched.Count != body.Count + 2 || !patched[first - 2].Calls(before) || !patched[time + 2].Calls(after)
            || !patched.Where((step, i) => i != first - 2 && i != time + 2).SequenceEqual(body)
            || !Window(patched).SequenceEqual(patched))
            throw new InvalidDataException($"expected one network window: {first}, {time}, edits={patched.Count-body.Count}");
        var unknown = new List<CodeInstruction>(body);
        unknown.RemoveAt(time);
        if (!Window(unknown).SequenceEqual(unknown))
            throw new InvalidDataException("network input must leave an unknown GameManager.Update alone");
        unknown = new List<CodeInstruction>(body);
        unknown.RemoveAt(first - 3);
        if (!Window(unknown).SequenceEqual(unknown))
            throw new InvalidDataException("network input must retain the native guard boundary");
        Console.WriteLine($"PASS native network window: after guards, before {body[first].operand}, directly after clock");
    }

    private static int Main(string[] args)
    {
        if (args.Length < 1 || args.Length > 2) throw new ArgumentException("pass the repository root and optional managed directory");
        string root = Path.GetFullPath(args[0]);
        string managed = args.Length == 2 ? Path.GetFullPath(args[1]) : Path.Combine(root, "binaries", "managed");
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string path = Path.Combine(managed, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        Assembly game = Assembly.LoadFrom(Path.Combine(managed, "Ifz.dll"));
        Assembly mod = Assembly.LoadFrom(Path.Combine(root, "modpack", "bin", "IFZ.ModPack.dll"));
        CheckSimulationClock(game, mod);
        Type gates = mod.GetType("IFZ.ModPack.BuildPlacementGates", true);
        string[][] cases = {
            new[] { "Gameplay.Rebuilding.ValidatableStructure", "IsInValidPosition", "StructureRules", "2" },
            new[] { "Gameplay.Rebuilding.ValidatableStructure", "IsInCorrectDistanceFromOtherStructures", "SpacingRules", "3" },
            new[] { "Gameplay.Rebuilding.Farmlands.AreaStructure", "IsInValidPosition", "AreaRoadRules", "2" },
            new[] { "Gameplay.Rebuilding.CustomBuildings.CustomBuildingData", "TestIsValid", "CustomCollisionRules", "1" },
            new[] { "Gameplay.Rebuilding.CustomBuildings.CustomBuildingData", "ArePointsOnGround", "CustomWaterRules", "1" },
            new[] { "Gameplay.Rebuilding.CustomBuildings.CustomBuildingData", "FilterWaterTag", "CustomWaterRules", "1" },
            new[] { "Gameplay.Rebuilding.Walls.WallConstructor", "IsValid", "WallRules", "4" }
        };
        int verifiedCases = 0;
        foreach (string[] sample in cases)
        {
            Type nativeType = game.GetType(sample[0], true);
            MethodInfo[] candidates = nativeType.GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(method => method.Name == sample[1]).ToArray();
            if (candidates.Length == 0 && sample[0] == "Gameplay.Rebuilding.Farmlands.AreaStructure")
            {
                Console.WriteLine("PASS " + sample[0] + "." + sample[1] + " removed; current game no longer imposes the old road override");
                continue;
            }
            MethodInfo patch = gates.GetMethod(sample[2], BindingFlags.Static | BindingFlags.NonPublic);
            int expected = int.Parse(sample[3]);
            Exception last = null;
            bool accepted = false;
            foreach (MethodInfo native in candidates)
            {
                try
                {
                    List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(native, out _);
                    object[] arguments = sample[2] == "SpacingRules" ? new object[] { original, native } : new object[] { original };
                    var transformed = ((IEnumerable<CodeInstruction>)patch.Invoke(null, arguments)).ToList();
                    if (transformed.Count - original.Count != expected) continue;
                    int index = 0;
                    foreach (CodeInstruction instruction in transformed)
                        if (index < original.Count && ReferenceEquals(instruction, original[index])) index++;
                    if (index != original.Count) throw new InvalidDataException("native instructions, labels or exception regions were replaced");
                    Console.WriteLine("PASS " + sample[0] + "." + sample[1] + " native=" + original.Count + " inserted=" + expected);
                    accepted = true;
                    verifiedCases++;
                    break;
                }
                catch (Exception error) { last = error; }
            }
            if (!accepted) throw new InvalidDataException("no compatible native overload for " + sample[0] + "." + sample[1], last);
        }
        Console.WriteLine("PASS native build IL: " + verifiedCases + " consumers, all native instructions retained");
        Type npc = game.GetType("NpcZoneController", true);
        MethodInfo factory = npc.GetMethod("MeasurePlaceForFarm", BindingFlags.Instance | BindingFlags.NonPublic);
        Type structure = game.GetType("Gameplay.Rebuilding.ValidatableStructure", true);
        MethodInfo npcHook = gates.GetMethod("NpcFarmPostfix", BindingFlags.Static | BindingFlags.NonPublic);
        if (factory == null || !structure.IsAssignableFrom(factory.ReturnType) || npcHook == null
            || npcHook.GetParameters().Length != 1 || npcHook.GetParameters()[0].Name != "__result"
            || npcHook.GetParameters()[0].ParameterType != typeof(object))
            throw new InvalidDataException("NPC farmland factory no longer supplies the retained validation subject");
        Type iterator = npc.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Single(t => t.Name.StartsWith("<TryMeasurePlaceForFarm>d__", StringComparison.Ordinal));
        MethodInfo moveNext = iterator.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic);
        List<CodeInstruction> farmSteps = PatchProcessor.GetOriginalInstructions(moveNext, out _);
        if (!farmSteps.Any(i => Equals(i.operand, factory))
            || !farmSteps.Any(i => i.operand is MethodInfo m && m.Name == "IsInValidPosition"))
            throw new InvalidDataException("NPC factory/coroutine validation path changed");
        Console.WriteLine("PASS native NPC isolation: factory returns a real ValidatableStructure, retained through coroutine validation");
        Type fish = game.GetType("Gameplay.ObjectOnMap.FishermanValidator", true);
        string[][] fishHooks = {
            new[] { "IsBlockingConstruction", "FisherCollisionPostfix" },
            new[] { "IsInMapBound", "FisherMapBoundPrefix" },
            new[] { "IsOnWater", "FisherWaterPostfix" },
            new[] { "IsWaterAreaOnWater", "FisherWaterAreaPostfix" }
        };
        foreach (string[] pair in fishHooks)
        {
            MethodInfo native = fish.GetMethod(pair[0], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo hook = gates.GetMethod(pair[1], BindingFlags.Static | BindingFlags.NonPublic);
            if (native == null || native.ReturnType != typeof(bool) || hook == null)
                throw new InvalidDataException("individual fisherman gate unavailable: " + pair[0]);
            ParameterInfo[] expected = native.GetParameters(), actual = hook.GetParameters();
            if (actual[actual.Length - 1].Name != "__result"
                || actual[actual.Length - 1].ParameterType != typeof(bool).MakeByRefType())
                throw new InvalidDataException("fisherman hook cannot receive native gate result");
            if ((pair[0] == "IsBlockingConstruction" || pair[0] == "IsInMapBound")
                && (expected.Length != 1 || actual.Length != 2 || expected[0].ParameterType != actual[0].ParameterType))
                throw new InvalidDataException("fisherman collider/bounds hook signature mismatch");
        }
        MethodInfo status = fish.GetMethod("GetPlaceStatus");
        List<CodeInstruction> fishing = PatchProcessor.GetOriginalInstructions(status, out _);
        if (fishing.Count(i => i.operand is MethodInfo m && m.Name == "IsInMapBound") != 2
            || !fishing.Any(i => i.operand is MethodInfo m && m.Name == "IsOnWater")
            || !fishing.Any(i => i.operand is MethodInfo m && m.Name == "IsWaterAreaOnWater"))
            throw new InvalidDataException("fisherman aggregate no longer executes the expected independent gates");
        Console.WriteLine("PASS native fisherman: individual collision, both map bounds and water hooks; aggregate/height logic retained");
        Type consumer = game.GetType("Gameplay.Units.FoodConsuming.FoodConsumer", true);
        Type rationing = mod.GetType("IFZ.ModPack.RationingPatches", true);
        MethodInfo eat = consumer.GetMethod("TryToConsume", BindingFlags.Instance | BindingFlags.Public);
        FieldInfo owner = consumer.GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic);
        if (eat == null || owner == null || owner.FieldType.FullName != "Gameplay.Units.Characters.Character"
            || !eat.GetParameters().Select(p => p.ParameterType.FullName).SequenceEqual(new[]
                { "Gameplay.GameResources.ResourcesContainer", "Gameplay.Units.FoodConsuming.FoodConsumingData" }))
            throw new InvalidDataException("native food consumer ownership/signature changed");
        MethodInfo prefix = rationing.GetMethod("FoodContextPrefix", BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo finalizer = rationing.GetMethod("FoodContextFinalizer", BindingFlags.Static | BindingFlags.NonPublic);
        if (prefix == null || prefix.ReturnType != typeof(void) || prefix.GetParameters().Length != 2
            || prefix.GetParameters()[0].Name != "__instance" || prefix.GetParameters()[0].ParameterType != typeof(object)
            || prefix.GetParameters()[1].Name != "__state" || !prefix.GetParameters()[1].IsOut
            || finalizer == null || finalizer.ReturnType != typeof(Exception)
            || !finalizer.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(object), typeof(Exception) }))
            throw new InvalidDataException("rationing context prefix/finalizer contract changed");
        Type laws = game.GetType("Gameplay.Laws.LawsController", true);
        MethodInfo modifier = laws.GetMethod("GetConsumptionModifier", Type.EmptyTypes);
        List<CodeInstruction> eating = PatchProcessor.GetOriginalInstructions(eat, out _);
        if (modifier == null || !eating.Any(i => Equals(i.operand, modifier)))
            throw new InvalidDataException("native consumption no longer invokes the scoped laws consumer");
        Console.WriteLine("PASS native rationing: FoodConsumer owner, two-argument entry, laws call and exception-safe context contract");
        VerifyRepath(game, mod);
        VerifyPerformancePeers(game, mod, managed);
        VerifyPartialAdaptation(game, mod);
        VerifyRewardNotifications(game);
        VerifyNativeConstruction(game);
        ConstructionHookContracts.Verify(game, mod);
        VehicleNativeContracts.Verify(game);
        AreaNativeContracts.Verify(game);
        PopulationNativeContracts.Verify(game);
        if (game.GetType("PowerGridsController", false) != null) PowerNativeContracts.Verify(game);
        VerifyPresentationHooks(game, mod);
        return 0;
    }

    private static void VerifyPerformancePeers(Assembly game, Assembly mod, string managed)
    {
        var mesh = Assembly.LoadFrom(Path.Combine(managed, "MeshAnimator.dll"));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        // Replay the production transpilers outside their initial install, as Harmony
        // does before a later peer can look for List.Sort, Remove or a native getter.
        void Replay(string hook, MethodInfo target, string call, int expected)
        {
            var rewrite = mod.GetType("IFZ.ModPack." + hook, true).GetMethod("Rewrite", flags);
            var input = PatchProcessor.GetOriginalInstructions(target, out var generator);
            var original = input.Select(op => (op.opcode, op.operand)).ToArray();
            object[] args = rewrite.GetParameters().Select(p => p.Name == "__originalMethod" ? (object)target
                : p.ParameterType == typeof(System.Reflection.Emit.ILGenerator) ? (object)generator : input).ToArray();
            var output = ((IEnumerable<CodeInstruction>)rewrite.Invoke(null, args)).ToList();
            if (!original.SequenceEqual(output.Select(op => (op.opcode, op.operand)))
                || output.Count(op => op.operand is MethodInfo m && m.Name == call) != expected)
                throw new InvalidDataException(hook + " changed a subsequent peer's input: " + target);
        }
        Replay("TargetSortOptimization", game.GetType("Gameplay.CollisionDetections.CollisionDetector", true)
            .GetMethod("SortGroupsByDistance", flags), "Sort", 1);
        Replay("MeshBatchOptimization", mesh.GetType("FSG.MeshAnimator.MeshAnimatorManager", true)
            .GetMethod("UpdateTick", flags), "Remove", 1);
        Replay("OutlinePassOptimization", game.GetType("OutlineEffect.OutlineEffect", true)
            .GetMethod("LateUpdate", flags), "get_Renderers", 3);
        Replay("DistanceCheckOptimization", game.GetType("Utilities.Extensions.VectorsExtensions", true)
            .GetMethods(flags).Single(m => m.Name == "InDistance" && m.GetParameters().Select(p => p.ParameterType.FullName)
                .SequenceEqual(new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "System.Single" })), "get_sqrMagnitude", 1);
        Console.WriteLine("PASS native performance: all four rewrites preserve peer IL during rebuild");
    }

    private static void VerifyPresentationHooks(Assembly game, Assembly mod)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type worker = game.GetType("UI.Tooltips.WorkerTooltip", true);
        Type tooltip = game.GetType("UI.Tooltips.TooltipUI", true);
        MethodInfo inherited = worker.GetMethod("Update", instance, null, Type.EmptyTypes, null);
        MethodInfo declared = tooltip.GetMethod("Update", instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
        MethodInfo resolve = mod.GetType("IFZ.ModPack.GameplayPresentation", true)
            .GetMethod("DeclaredImplementation", BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo target = resolve?.Invoke(null, new object[] { inherited }) as MethodInfo;
        if (inherited == null || declared == null || target == null || target.ReflectedType != target.DeclaringType
            || target.DeclaringType != tooltip || target.MetadataToken != declared.MetadataToken
            || PatchProcessor.GetOriginalInstructions(target, out _).Count == 0)
            throw new InvalidDataException("worker cursor hook must use the declared native TooltipUI.Update implementation");
        MethodInfo hide = worker.GetMethod("Hide", instance, null, new[] { typeof(bool) }, null);
        MethodInfo resolvedHide = resolve.Invoke(null, new object[] { hide }) as MethodInfo;
        if (resolvedHide == null || resolvedHide.DeclaringType != worker || resolvedHide.ReflectedType != worker
            || resolvedHide.MetadataToken != hide.MetadataToken)
            throw new InvalidDataException("declared native worker override must not be replaced by TooltipUI.Hide");
        Console.WriteLine("PASS native presentation startup: inherited cursor hook uses its declaring method and worker override is retained");
    }

    private static void VerifyNativeConstruction(Assembly game)
    {
        string[][] methods = {
            new[] { "Gameplay.ResourceDetection", "OnTriggerEnter", "System.Void", "UnityEngine.Collider" },
            new[] { "Gameplay.Scavenge.ScavengeHandler", "Execute", "System.Void" },
            new[] { "Gameplay.Scavenge.ScavengeHandler", "EnablePointerScavengeMode", "System.Void", "System.Single" },
            new[] { "Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaScavengeCursor", "FinishSortJob", "System.Void" },
            new[] { "Gameplay.GameResources.ResourcesController", "Create", "Gameplay.GameResources.Resource", "Gameplay.GameResources.ResourceCrate", "UnityEngine.Vector3", "System.Boolean", "System.Single", "System.Single" },
            new[] { "Gameplay.GameResources.ResourcesContainer", "InvokeResourcesUpdated", "System.Void" },
            new[] { "UI.SquadLabel", "SetScavengingProgress", "System.Void", "System.Single" },
            new[] { "UI.InfoPanels.SquadPanelInfo", "UpdateHeader", "System.Void" },
            new[] { "UI.InfoPanels.SquadPanelInfo", "UpdateScavengeProgress", "System.Void", "System.Single" },
            new[] { "Gameplay.Units.Player.PlayerGroupStatusHandler", "GetPlayerGroupStatus", "Gameplay.Units.Player.PlayerGroupStatus" },
            new[] { "Controllers.HqController", "OnStructureStateChanged", "System.Void", "Gameplay.Rebuilding.Structure" },
            new[] { "Gameplay.GameResources.ResourcesContainer", "ForceAddResource", "System.Void", "Gameplay.GameResources.ResourceID", "System.Single", "Gameplay.GameResources.ResourceAddReason" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ExtraAdaptationWork", "SetStartPartialValue", "System.Void", "System.Single" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ExtraAdaptationWork", "SetStartHealthDiff", "System.Void", "System.Single" },
            new[] { "Gameplay.Units.Health", "SetMaxHpWithoutIncrease", "System.Void", "System.Single" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "CancelWork", "System.Void" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "DeleteWork", "System.Void" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "Execute", "Gameplay.Units.Player.Workers.WorkSystem.WorkStatus", "Gameplay.Units.Characters.Character" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.BuildStructureWork", "Execute", "Gameplay.Units.Player.Workers.WorkSystem.WorkStatus", "Gameplay.Units.Characters.Character" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ExtraAdaptationWork", "DeleteWork", "System.Void" },
            new[] { "Gameplay.Rebuilding.Structure", "DropResources", "System.Void" },
            new[] { "Gameplay.Scavenge.ScavengeWork", "Execute", "System.Void", "Gameplay.Units.Characters.Character", "System.Single" },
            new[] { "Gameplay.Buildings.Building", "InitializeScavengeWorkAndGenerateResources", "System.Void" }
        };
        foreach (string[] entry in methods)
        {
            Type type = game.GetType(entry[0], true);
            MethodInfo method = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SingleOrDefault(m => m.Name == entry[1] && m.GetParameters().Select(p => p.ParameterType.FullName).SequenceEqual(entry.Skip(3)));
            if (method == null || method.ReturnType.FullName != entry[2])
                throw new InvalidDataException("native construction signature changed: " + entry[0] + "." + entry[1]
                    + "; actual=" + string.Join(";", type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(m => m.Name == entry[1]).Select(m => m.ToString())));
        }
        Console.WriteLine("PASS native construction: cancellation, refund, extension rollback, health and scavenge signatures verified");
    }

    private static void VerifyPartialAdaptation(Assembly game, Assembly mod)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type adapt = game.GetType("Controllers.AdaptController", true);
        Type config = game.GetType("Gameplay.Buildings.AdaptConfig", true);
        FieldInfo settings = adapt.GetField("_adaptConfig", instance);
        MethodInfo minimumVolume = config.GetProperty("MinVolumeForPartialAdapt").GetMethod;
        MethodInfo minimumDifference = config.GetProperty("MinimalRatioDiffForExtraAdapt").GetMethod;
        if (settings == null || settings.FieldType != config
            || !PatchProcessor.GetOriginalInstructions(adapt.GetMethod("CanBeFullyAdapted"), out _)
                .Any(i => Equals(i.operand, minimumVolume))
            || !PatchProcessor.GetOriginalInstructions(adapt.GetMethod("HandleOnDeselect", instance), out _)
                .Any(i => Equals(i.operand, minimumDifference)))
            throw new InvalidDataException("native partial-adaptation configuration or extension gate changed");
        Type cursor = game.GetType("UI.PartialAdaptCursor", true);
        MethodInfo release = cursor.GetMethod("OnReleasedPrimary");
        MethodInfo reset = cursor.GetMethod("Reset");
        if (!PatchProcessor.GetOriginalInstructions(release, out _).Any(i => Equals(i.operand, reset))
            || cursor.GetProperty("AdaptValue")?.PropertyType != typeof(float)
            || game.GetType("Gameplay.Rebuilding.PartialBuildingHandler", true)
                .GetProperty("CurrentPartialValue")?.PropertyType != typeof(float))
            throw new InvalidDataException("native cursor cleanup or authoritative share contract changed");
        Type bridge = mod.GetType("IFZ.ModPack.NetNative", true);
        MethodInfo forward = bridge.GetMethod("ForwardPartial", BindingFlags.Static | BindingFlags.NonPublic);
        if (forward == null || PatchProcessor.GetOriginalInstructions(forward, out _)
            .Any(i => i.operand is FieldInfo field && field.Name == "OrderAdopt"))
            throw new InvalidDataException("exact partial target can escape into the small-building proximity search");
        Console.WriteLine("PASS native partial adaptation: cursor cleanup, volume split, extension threshold and exact-target routing verified");
    }

    private static void VerifyRewardNotifications(Assembly game)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type container = game.GetType("Gameplay.GameResources.ResourcesContainer", true);
        FieldInfo added = container.GetField("OnResourceAdded", instance);
        FieldInfo updated = container.GetField("OnResourcesUpdated", instance);
        if (added == null || added.FieldType.GetMethod("Invoke").GetParameters().Length != 4
            || updated == null || updated.FieldType != typeof(Action))
            throw new InvalidDataException("native resource notification backing fields changed");
        MethodInfo deposit = container.GetMethod("ForceAddResource");
        List<CodeInstruction> body = PatchProcessor.GetOriginalInstructions(deposit, out _);
        int written = body.FindIndex(i => i.operand is MethodInfo method && method.Name == "AddUsedCapacity");
        int addedAt = body.FindIndex(i => Equals(i.operand, added));
        int updatedAt = body.FindIndex(i => Equals(i.operand, updated));
        Type main = game.GetType("Gameplay.GameResources.MainResourcesContainer", true);
        List<CodeInstruction> mainBody = PatchProcessor.GetOriginalInstructions(main.GetMethod("ForceAddResource"), out _);
        int baseDeposit = mainBody.FindIndex(i => Equals(i.operand, deposit));
        int shelfLife = mainBody.FindIndex(i => i.operand is FieldInfo field && field.Name == "_foodQuantityPerShelfTime");
        if (written < 0 || addedAt <= written || updatedAt <= addedAt || baseDeposit < 0 || shelfLife <= baseDeposit)
            throw new InvalidDataException("native resource commit, notification order or derived shelf-life boundary changed");
        Console.WriteLine("PASS native rewards: commit precedes added/updated notifications; derived food bookkeeping follows the base deposit");
    }

    private static void VerifyRepath(Assembly game, Assembly mod)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags hooks = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type movement = game.GetType("Gameplay.Units.Movements.Movement", true);
        Type finder = game.GetType("Gameplay.Units.Movements.Paths.PathFinder", true);
        MethodInfo outer = movement.GetMethod("Repath", Type.EmptyTypes);
        MethodInfo request = finder.GetMethods(instance).Single(m => m.Name == "Repath");
        if (outer == null || outer.ReturnType != typeof(void) || request.ReturnType != typeof(void)
            || !request.GetParameters().Select(p => p.ParameterType.FullName).SequenceEqual(new[] { "UnityEngine.Vector3" }))
            throw new InvalidDataException("native repath signatures changed");
        List<CodeInstruction> body = PatchProcessor.GetOriginalInstructions(outer, out _);
        int work = body.FindIndex(i => i.operand is MethodInfo m && m.Name == "OnRepath"
            && m.DeclaringType.FullName == "Gameplay.Units.Workers.WorkModule");
        int leaf = body.FindIndex(i => Equals(i.operand, request));
        if (work < 0 || leaf <= work) throw new InvalidDataException("Movement work refresh no longer precedes leaf path calculation");
        string[][] force = {
            new[] { "Gameplay.Units.Movements.RepathModifier", "OnGraphsPostUpdate", "Gameplay.Units.Movements.Movement" },
            new[] { "Gameplay.Units.Movements.GroupRepathModifier", "OnGraphsPostUpdate", "Gameplay.Units.Movements.GroupMovement" },
            new[] { "Gameplay.Units.Group", "HandleShowGroupCharacters", "Gameplay.Units.Movements.GroupMovement" }
        };
        foreach (string[] boundary in force)
        {
            MethodInfo method = game.GetType(boundary[0], true).GetMethod(boundary[1], instance);
            if (method == null || method.ReturnType != typeof(void)
                || !PatchProcessor.GetOriginalInstructions(method, out _).Any(i => i.operand is MethodInfo m
                    && m.Name == "Repath" && m.DeclaringType.FullName == boundary[2]))
                throw new InvalidDataException("forced native path boundary changed: " + boundary[0]);
        }
        Type perf = mod.GetType("IFZ.ModPack.PerformanceHooks", true);
        foreach (string prefix in new[] { "MovementRepathPrefix", "ForcedRepathPrefix" })
        {
            MethodInfo method = perf.GetMethod(prefix, hooks);
            ParameterInfo[] args = method?.GetParameters();
            if (method == null || method.ReturnType != typeof(void) || args.Length != 1
                || args[0].Name != "__state" || !args[0].IsOut || args[0].ParameterType != typeof(bool).MakeByRefType())
                throw new InvalidDataException("unsafe movement scope prefix: " + prefix);
        }
        foreach (string finalizer in new[] { "MovementRepathFinalizer", "ForcedRepathFinalizer" })
        {
            MethodInfo method = perf.GetMethod(finalizer, hooks);
            if (method == null || method.ReturnType != typeof(Exception)
                || !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(bool), typeof(Exception) }))
                throw new InvalidDataException("unsafe movement scope finalizer: " + finalizer);
        }
        MethodInfo gate = perf.GetMethod("PathRepathPrefix", hooks);
        if (gate == null || gate.ReturnType != typeof(bool)
            || !gate.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(object) }))
            throw new InvalidDataException("leaf repath hook cannot receive native finder instance");
        MethodInfo eco = game.GetType("Achievements.EcoAchievementTrigger", true).GetMethod("CustomUpdate");
        object protection = perf.GetMethod("NativeCadenceRequirement", hooks).Invoke(null, new object[] { eco });
        if (protection == null || !PatchProcessor.GetOriginalInstructions(eco, out _).Any(i => i.operand is MethodInfo m
            && m.Name == "IsMoving" && m.DeclaringType == movement))
            throw new InvalidDataException("transient native vehicle movement is not protected from old throttle configs");
        Type movingValues = game.GetType("Gameplay.Units.Movements.OnMoveValueUpdate", true);
        MethodInfo movingUpdate = movingValues.GetMethod("CustomUpdate");
        FieldInfo callbacks = movingValues.GetField("OnPositionChanged");
        List<CodeInstruction> awake = PatchProcessor.GetOriginalInstructions(movement.GetMethod("Awake", instance), out _);
        bool nodeCallback = awake.Any(i => i.operand is MethodInfo m && m.Name == "UpdateNodeTag");
        bool expeditionCallback = awake.Any(i => i.operand is MethodInfo m && m.Name == "UpdateIsOnExpedition");
        bool groundCallback = awake.Any(i => i.operand is MethodInfo m && m.Name == "UpdateIsOnGround");
        if (callbacks == null || movingUpdate == null
            || perf.GetMethod("NativeCadenceRequirement", hooks).Invoke(null, new object[] { movingUpdate }) == null
            || nodeCallback != expeditionCallback || !groundCallback)
            throw new InvalidDataException("movement state callbacks are not protected from presentation throttling");
        Console.WriteLine("PASS native performance: work refresh precedes leaf Repath; 3 forced boundaries, exception-safe scopes and ecological movement consumer verified");
        Console.WriteLine("PASS native movement: position refresh and its supported navigation/ground callbacks cannot be skipped by old throttle configs");
    }
}
