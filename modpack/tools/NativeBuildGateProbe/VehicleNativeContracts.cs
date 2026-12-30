using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

// Include this file in NativeBuildGateProbe and call Verify(game).
internal static class VehicleNativeContracts
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Verify(Assembly game)
    {
        string[][] hooks = {
            new[] { "UI.InfoPanels.AbandonedVehiclePanelInfo", "StartRepair", "System.Void" },
            new[] { "UI.InfoPanels.SquadPanelInfo", "StartRepair", "System.Void" },
            new[] { "UI.InfoPanels.VehicleInRepairPanel", "OnCancelButtonClicked", "System.Void" },
            new[] { "Gameplay.Units.Player.OrdersHandlers", "GiveOrder", "System.Void", "Gameplay.Units.Orders.Order", "System.Boolean", "System.Boolean", "System.Boolean", "System.Boolean" },
            new[] { "Gameplay.Vehicles.Vehicle", "CustomUpdate", "System.Void" },
            new[] { "Gameplay.Vehicles.Vehicle", "InitRepairWork", "System.Void", "System.Boolean" },
            new[] { "Gameplay.Vehicles.Vehicle", "DestroyVehicle", "System.Void" },
            new[] { "Gameplay.Vehicles.Vehicle", "OnDestroyExplicitly", "System.Void" },
            new[] { "Gameplay.Units.Player.AmmunitionHandler", "AddAmmo", "System.Void", "System.Single" },
            new[] { "Gameplay.Units.ItemsContainer", "TryRefillAmmo", "System.Void", "Gameplay.GameResources.ResourcesContainer" },
            new[] { "UI.InfoPanels.WorkersCountChanger", "SetWork", "System.Void", "Gameplay.Units.Player.Workers.WorkSystem.WorkBase" },
            new[] { "Gameplay.Units.Player.Workers.WorkSystem.WorkBase", "GetTiredWorkersCount", "System.Int32" },
            new[] { "Gameplay.Vehicles.Vehicle", "AssignOwner", "System.Void", "Gameplay.Units.Group" }
        };
        foreach (string[] hook in hooks)
        {
            MethodInfo native = game.GetType(hook[0], true).GetMethod(hook[1], Members);
            Require(native != null && native.ReturnType.FullName == hook[2]
                && native.GetParameters().Select(p => p.ParameterType.FullName).SequenceEqual(hook.Skip(3)),
                "vehicle native hook: " + hook[0] + "." + hook[1]);
        }
        Type vehicle = game.GetType("Gameplay.Vehicles.Vehicle", true);
        Type handler = game.GetType("Gameplay.Units.VehicleHandler", true);
        Type groupType = game.GetType("Gameplay.Units.Group", true);
        Require(game.GetType("UI.InfoPanels.SquadPanelInfo", true).GetProperty("Squad", Members)?.PropertyType == groupType
            && handler.GetProperty("Vehicle", Members)?.PropertyType == vehicle,
            "vehicle squad repair can locate the occupied vehicle before dismount");
        MethodInfo leave = handler.GetMethod("UnassignVehicle", Members);
        var leaveArgs = leave?.GetParameters();
        Require(leave?.ReturnType == typeof(void) && leaveArgs.Length is 1 or 2 && leaveArgs.All(p => p.ParameterType == typeof(bool)),
            "vehicle dismount supports legacy or passenger-aware signature");
        if (leaveArgs.Length == 2)
            Require(Field(vehicle, "AdditionalSquadsIds")?.FieldType == typeof(System.Collections.Generic.HashSet<string>)
                && Field(vehicle, "_squadsController") != null
                && vehicle.GetMethod("UnassignPassengerSquads", Members, null, Type.EmptyTypes, null)?.ReturnType == typeof(void)
                && vehicle.GetMethod("TryBoardSquad", Members, null, new[] { groupType }, null)?.ReturnType == typeof(bool),
                "vehicle repair can dismount and reseat passengers");
        Type repair = game.GetType("VehicleRepairWork", true);
        MethodInfo execute = repair.GetMethod("Execute", Members);
        Require(execute != null && execute.ReturnType.IsEnum
            && Enum.IsDefined(execute.ReturnType, "InProgress")
            && execute.GetParameters().Select(p => p.ParameterType.FullName)
                .SequenceEqual(new[] { "Gameplay.Units.Characters.Character" }),
            "vehicle native hook: VehicleRepairWork.Execute(Character), enum InProgress");

        string[][] fields = {
            new[] { "UI.InfoPanels.AbandonedVehiclePanelInfo", "_vehicle" },
            new[] { "UI.InfoPanels.VehicleInRepairPanel", "_displayedWork", "_displayedVehicle" },
            new[] { "UI.InfoPanels.WorkersCountChanger", "_work", "_gameKeysController", "_isAlarm" },
            new[] { "Gameplay.Units.Player.OrdersHandlers", "_group", "_gameKeysController" },
            new[] { "Gameplay.Vehicles.Vehicle", "_repairWork", "_stockroomsController" },
            new[] { "Controllers.VehiclesController", "_vehicleFactory" },
            new[] { "VehicleRepairWork", "_resourcesDispatcher", "_stockroomsController", "_workers", "_workersWorking", "_maxWorkers", "_initialMaxWorkers", "_priority" }
        };
        foreach (string[] group in fields)
            foreach (string field in group.Skip(1))
                Require(Field(game.GetType(group[0], true), field) != null, "vehicle native field: " + group[0] + "." + field);

        MethodInfo start = game.GetType(hooks[0][0], true).GetMethod("StartRepair", Members);
        var startIl = PatchProcessor.GetOriginalInstructions(start, out _);
        int dismount = startIl.FindIndex(i => i.operand is MethodInfo m && m.Name == "UnassignVehicle");
        int initialize = startIl.FindIndex(i => i.operand is MethodInfo m && m.Name == "InitRepairWork");
        Require(dismount >= 0 && initialize > dismount, "vehicle native repair dismounts before creating the work");

        Type take = game.GetType("Gameplay.Units.Orders.TakeVehicleOrder", true);
        ConstructorInfo constructor = take.GetConstructor(new[] { vehicle });
        var takeIl = PatchProcessor.GetOriginalInstructions(constructor, out _);
        Require(takeIl.Any(i => i.operand is MethodInfo m && m.Name == "add_OnDestroyed")
            && takeIl.Any(i => i.operand is MethodInfo m && m.Name == "add_OnOwnerChanged"),
            "vehicle native take constructor owns both subscriptions before queuing");

        Type controller = game.GetType("Controllers.VehiclesController", true);
        FieldInfo factory = Field(controller, "_vehicleFactory");
        Require(factory.FieldType.DeclaringType == vehicle, "vehicle controller uses Vehicle.Factory rather than its inner prefab factory");
        MethodInfo create = factory.FieldType.GetMethod("Create", Members);
        var createIl = PatchProcessor.GetOriginalInstructions(create, out _);
        Require(createIl.Any(i => i.operand is MethodInfo m && m.Name == "set_Id"),
            "vehicle outer factory assigns the stable saved Id");

        Type serialized = game.GetType("VehicleSerialized", true);
        ConstructorInfo snapshot = serialized.GetConstructors(Members)
            .Where(candidate => candidate.GetParameters().Length >= 1
                && candidate.GetParameters()[0].ParameterType == vehicle
                && (candidate.GetParameters().Length == 1
                    || candidate.GetParameters().Length == 2 && candidate.GetParameters()[1].ParameterType == typeof(bool)))
            .OrderByDescending(candidate => candidate.GetParameters().Length).FirstOrDefault();
        Require(snapshot != null, "vehicle snapshot has either legacy (Vehicle) or current (Vehicle, bool) constructor");
        var snapshotIl = PatchProcessor.GetOriginalInstructions(snapshot, out _);
        Require(snapshotIl.Any(i => i.operand is MethodInfo m && m.Name == "get_localEulerAngles"),
            "vehicle snapshot carries local rotation for existing replica updates");
        Console.WriteLine($"PASS native vehicle contract: {hooks.Length + 1} hook endpoints, inherited fields, repair/take/factory/rotation IL");
    }

    private static FieldInfo Field(Type type, string name)
    {
        for (; type != null; type = type.BaseType)
        {
            FieldInfo field = type.GetField(name, Members | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        return null;
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidDataException(detail);
        Console.WriteLine("PASS " + detail);
    }
}
