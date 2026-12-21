using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static class PowerNativeContracts
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Verify(Assembly game)
    {
        Type controller = game.GetType("Gameplay.ObjectOnMap.PlaceableObjectsController", true);
        Type electric = game.GetType("MapEssentials.MapObjects.Electricity.ElectricController", true);
        foreach (string field in new[] { "SolarFarmsController", "WindTurbinesController", "ElectricController" })
            Require(controller.GetField(field, Instance) != null, "power router field: " + field);

        MethodInfo createPole = electric.GetMethod("CreateElectricPole", Instance);
        Require(createPole != null && createPole.GetParameters().Length == 2
            && createPole.GetParameters()[1].ParameterType == typeof(bool),
            "electric pole construction owns draft and generated-state initialization");
        foreach (string name in new[] { "AddPole", "ConnectPolesAndUpdateCables", "TryConnectConsumerAndUpdateCables" })
            Require(electric.GetMethods(Instance).Any(method => method.Name == name && method.GetParameters().Length > 0),
                "electric controller registration/topology endpoint: " + name);

        Type factory = game.GetType("Gameplay.Rebuilding.StructuresController`1", true);
        Type solar = game.GetType("Gameplay.Rebuilding.Electricity.SolarFarm", true);
        Type wind = game.GetType("Gameplay.Rebuilding.Electricity.WindTurbine", true);
        foreach (Type target in new[] { solar, wind })
        {
            Type bound = factory.MakeGenericType(target);
            MethodInfo create = bound.GetMethod("CreateStructure", Instance);
            ParameterInfo[] parameters = create == null ? new ParameterInfo[0] : create.GetParameters();
            Require(create != null && create.ReturnType == target && parameters.Length == 2
                && parameters[1].ParameterType == typeof(bool) && parameters[1].IsOptional,
                "renewable controller CreateStructure(draft, optional generated flag): " + target.Name);
        }

        Type plant = game.GetType("Gameplay.Production.PowerPlantWork", true);
        MethodInfo resource = plant.GetMethod("SetSelectedResourceType", Instance);
        MethodInfo output = plant.GetMethod("SetCurrentElectricityProduction", Instance);
        MethodInfo update = plant.GetMethod("CustomUpdate", Instance);
        Require(resource != null && resource.GetParameters().Single().ParameterType.IsEnum
            && plant.GetProperty("SelectedResourceType", Instance)?.PropertyType == resource.GetParameters()[0].ParameterType,
            "power plant fuel selection uses the native resource enum");
        Type panel = game.GetType("UI.InfoPanels.NestedUIElements.PowerPlantPanel", true);
        MethodInfo select = panel.GetMethod("SelectResource", Instance);
        Require(select != null && select.ReturnType == typeof(void)
            && select.GetParameters().Single().ParameterType == resource.GetParameters()[0].ParameterType
            && panel.GetField("_building", Instance)?.FieldType == game.GetType("Gameplay.Buildings.Building", true),
            "power plant fuel requests originate at the panel, independently of native loading and replay");
        Require(output != null && output.GetParameters().Single().ParameterType == typeof(float)
            && plant.GetProperty("CurrentElectricityProduction", Instance)?.PropertyType == typeof(float),
            "power plant mirror owns current electricity production");
        Require(update != null && update.ReturnType == typeof(void),
            "guest power-plant resource consumption has a suppressible update boundary");
        Type living = game.GetType("Gameplay.Electricity.LivingQuartersElectricityHandler", true);
        Type energyType = game.GetType("EnergySourceType", true);
        Require(living.GetProperty("LivingQuartersEnergySourceType", Instance)?.PropertyType == energyType
            && living.GetMethod("SetLivingQuartersEnergySourceType", Instance)?.GetParameters().Single().ParameterType
                == energyType,
            "living-quarters lighting energy selection mirrors and replays through the native handler");
        MethodInfo execute = plant.GetMethod("Execute", Instance);
        Require(execute != null && execute.ReturnType.IsEnum
            && Enum.IsDefined(execute.ReturnType, "InProgress"),
            "power-plant work execution returns the native InProgress status");

        Type grids = game.GetType("PowerGridsController", true);
        foreach (string name in new[] { "_powerGrids", "_consumerToGridMap", "_subscribedElectricPoles", "_gridsWithUpdateRoutine" })
            Require(grids.GetField(name, Instance)?.FieldType.GetMethod("Clear", Type.EmptyTypes) != null,
                "native grid rebuild can clear " + name);
        Require(grids.GetMethod("UnsubscribeElectricPoleEvents", Instance)?.GetParameters().Length == 1
            && grids.GetMethod("UnsubscribeProviderEvents", Instance)?.GetParameters().Length == 1,
            "native grid rebuild can release pole and provider callbacks");
        MethodInfo restore = grids.GetMethod("RestorePowerGrids", Instance);
        Require(restore != null && restore.GetParameters().Length == 2
            && restore.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(System.Collections.Generic.IReadOnlyList<>)
            && restore.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(System.Collections.Generic.IReadOnlyList<>),
            "native power-grid restore accepts serialized grids and claimed streetlights");
        Type grid = game.GetType("PowerGridData", true);
        MethodInfo recalc = grid.GetMethod("RecalculateEnergyGrid", Instance);
        Require(recalc != null && recalc.ReturnType == typeof(void),
            "guest electricity simulation has a native recalculation boundary");
        Type serialized = game.GetType("PowerGridSerialized", true);
        Type structure = game.GetType("StructureSerialized", true);
        Require(serialized != null && serialized.GetConstructor(Type.EmptyTypes) != null
            && serialized.GetProperty("ElectricPoleIds", Instance) != null
            && serialized.GetProperty("Providers", Instance) != null
            && serialized.GetProperty("Consumers", Instance) != null
            && structure != null && structure.GetConstructor(new[] { typeof(string), typeof(Type) }) != null,
            "serialized grid memberships can be rebuilt without game-version type binding");

        Type streetlight = game.GetType("Gameplay.ObjectOnMap.StreetlightStructure", true);
        Type serializedStreetlight = game.GetType("SerializedStreetlight", true);
        Type streetlightObject = game.GetType("Gameplay.ObjectOnMap.Streetlight", true);
        Type lightPanel = game.GetType("UI.InfoPanels.NestedUIElements.StreetlightSourceContainer", true);
        PropertyInfo areaWork = streetlightObject.GetProperty("IsInAreaWork", Instance);
        MethodInfo bulkToggle = lightPanel.GetMethod("SetElectricityEnabledForAllStreetlights", Instance);
        Require(areaWork?.PropertyType == typeof(bool) && bulkToggle != null
            && bulkToggle.ReturnType == typeof(void)
            && bulkToggle.GetParameters().Single().ParameterType == typeof(bool),
            "bulk streetlight controls expose the native area-work exclusion boundary");
        Type consumer = game.GetType("IElectricConsumer", true);
        MethodInfo consumerAssigned = consumer.GetMethod("SetAssignedToPowerGrid", Instance);
        MethodInfo consumerConsumption = consumer.GetMethod("SetCurrentElectricConsumption", Instance);
        InterfaceMapping consumerMap = streetlight.GetInterfaceMap(consumer);
        bool assignmentMapped = consumerMap.InterfaceMethods.Any(method => method == consumerAssigned)
            && consumerMap.TargetMethods[Array.IndexOf(consumerMap.InterfaceMethods, consumerAssigned)].ReturnType == typeof(void);
        bool consumptionMapped = consumerMap.InterfaceMethods.Any(method => method == consumerConsumption)
            && consumerMap.TargetMethods[Array.IndexOf(consumerMap.InterfaceMethods, consumerConsumption)].ReturnType == typeof(void);
        Require(consumerAssigned?.GetParameters().Single().ParameterType == typeof(bool)
            && consumerConsumption?.GetParameters().Single().ParameterType == typeof(float)
            && streetlight.GetProperty("AssignedToPowerGrid", Instance)?.PropertyType == typeof(bool)
            && streetlight.GetProperty("CurrentElectricConsumption", Instance)?.PropertyType == typeof(float)
            && assignmentMapped && consumptionMapped,
            "streetlight consumers must replay through the native interface to update assignment, consumption and lights");
        Require(streetlight.GetMethod("MarkAsClaimedByPlayer", Instance) != null
            && serializedStreetlight.GetConstructor(new[] { typeof(long), typeof(bool) }) != null
            && streetlight.GetMethod("SetElectricityEnabled", Instance)?.GetParameters().Single().ParameterType == typeof(bool)
            && streetlight.GetMethod("SetAssignedToPowerGrid", Instance) != null
            && streetlight.GetMethod("SetCurrentElectricConsumption", Instance) != null,
            "streetlight claim, enabled-state and grid-consumer mirror endpoints");
        Type energy = game.GetType("EnergySourceContainer", true);
        Type livingUi = game.GetType("LivingEnergySourceContainer", true);
        Type lights = game.GetType("UI.InfoPanels.NestedUIElements.StreetlightSourceContainer", true);
        Require(energy.GetMethod("SetCurrentEnergySource", Instance) != null
            && energy.GetMethod("SetCurrentEnergySource", Instance).GetParameters().Single().ParameterType.IsEnum
            && livingUi.GetMethod("SetEnergySource", Instance)?.GetParameters().Single().ParameterType.IsEnum == true
            && lights.GetMethod("SetElectricityEnabled", Instance)?.GetParameters().Single().ParameterType == typeof(bool),
            "guest energy-source and streetlight UI mutations have exact interception boundaries");
        Console.WriteLine("PASS native electricity: renewable controllers, poles, power plants, grids, streetlights and authority boundaries");
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidDataException(label);
        Console.WriteLine("PASS " + label);
    }
}
