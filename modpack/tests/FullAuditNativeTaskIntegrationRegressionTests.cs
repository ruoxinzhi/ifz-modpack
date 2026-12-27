using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;
using UnityEngine;

internal static class FullAuditNativeTaskIntegrationRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Person
    { public string Id; public Vector3 Position; }
    private sealed class Vehicle
    { public string Id; public Vector3 Position; public object Owner; }
    private sealed class Work
    {
        public Vehicle VehicleBeingRepaired;
        public Person Assigned;
        public object GetRelatedStructure() { return null; }
        public Vector3 GetPosition() { return VehicleBeingRepaired.Position; }
        public bool AddWorker(Person person)
        {
            bool result = false;
            if (!NetPopulation.AssignmentPrefix(this, person, ref result)) return result;
            Assigned = person; return true;
        }
    }
    private sealed class Workers
    { public List<Person> AvailableWorkers { get; } = new List<Person>(); }

    public static void Run(Action<string, bool, string> check)
    {
        CommandDispatch(check); StateDispatch(check); NonBuildingLabor(check); SavedVehicleOwners(check); TaskSaveLifecycle(check);
    }
    private static void CommandDispatch(Action<string, bool, string> check)
    {
        Func<bool> area = NetAreaWorks.Active, vehicle = NetVehicleRepairs.Active, construction = NetConstructionOrders.Active;
        try
        {
            NetAreaWorks.Active = NetVehicleRepairs.Active = NetConstructionOrders.Active = () => false;
            NetMessage[] commands = {
                NetAreaWorks.EncodeIntent(new NetAreaWorks.Intent { Kind = NetAreaWorks.Cancel, Key = "missing", Generation = 1 }, 41),
                NetVehicleRepairs.Encode(new NetVehicleRepairs.Intent { Kind = NetVehicleRepairs.Cancel, Key = "missing", Generation = 1 }, 42),
                NetConstructionOrders.Encode(new NetConstructionOrders.Intent { Key = "missing", Slot = "BuildWork", Generation = 1 }, 43)
            };
            string[] expected = { NetAreaWorks.ExecutePayload(commands[0].Payload), Result(NetVehicleRepairs.ExecuteCommand(commands[1])),
                NetConstructionOrders.ExecutePayload(commands[2].Payload) };
            for (int i = 0; i < commands.Length; i++)
            {
                NetMessage reply = NetCmd.Execute(commands[i], new NetCmd.Env());
                var reader = new NetReader(reply.Payload); ushort id = reader.U16(); bool ok = reader.Bool(); string text = reader.Text();
                check("Native task command: authenticated dispatcher reaches task kind " + commands[i].Payload[2] + " and preserves its rejection and receipt",
                    id == 41 + i && !ok && text == expected[i], "id=" + id + " actual=" + text + " expected=" + expected[i]);
            }
        }
        finally { NetAreaWorks.Active = area; NetVehicleRepairs.Active = vehicle; NetConstructionOrders.Active = construction; }
    }
    private static string Result(NetMessage message)
    { var reader = new NetReader(message.Payload); reader.U16(); reader.Bool(); return reader.Text(); }
    private static void StateDispatch(Action<string, bool, string> check)
    {
        FieldInfo callback = typeof(NetSession).GetField("OnNativeTaskState");
        MethodInfo dispatch = typeof(NetSession).GetMethod("Dispatch", BindingFlags.Instance | BindingFlags.NonPublic);
        foreach (NetRole role in new[] { NetRole.Client, NetRole.Host })
        {
            using (var session = new NetSession(role, "1.3.6"))
            {
                int delivered = 0;
                if (callback != null) callback.SetValue(session, (Action<NetMessage>)(message => delivered++));
                foreach (byte type in new[] { NetAreaWorks.MessageType, NetVehicleRepairs.StateMessage, NetConstructionOrders.StateMessage })
                    dispatch.Invoke(session, new object[] { new NetMessage(type, new byte[0]) });
                check("Native task state: " + role + " dispatch obeys host-to-guest authority",
                    callback != null && delivered == (role == NetRole.Client ? 3 : 0), "delivered=" + delivered);
            }
        }
    }
    private static void NonBuildingLabor(Action<string, bool, string> check)
    {
        NetPopulation.SaveData people = NetPopulation.Export();
        Dictionary<string, string> owners = NetVehicleRepairs.ExportOwners();
        Func<bool> active = NetPopulation.Active, guest = NetPopulation.GuestMode;
        try
        {
            var host = new Person { Id = "native-task-host", Position = new Vector3(0, 0, 0) };
            var far = new Person { Id = "native-task-far", Position = new Vector3(99, 0, 0) };
            var near = new Person { Id = "native-task-near", Position = new Vector3(11, 0, 0) };
            var imported = new NetPopulation.SaveData(); imported.People[host.Id] = "p0"; imported.People[far.Id] = imported.People[near.Id] = "p3";
            NetPopulation.Import(imported); NetPopulation.Active = () => true; NetPopulation.GuestMode = () => false;
            NetVehicleRepairs.ImportOwners(new Dictionary<string, string> { { "native-task-car", "p3" } });
            var work = new Work { VehicleBeingRepaired = new Vehicle { Id = "native-task-car", Position = new Vector3(10, 0, 0) } };
            bool result = false; bool accepted = NetPopulation.AssignmentPrefix(work, near, ref result);
            bool refusedHost = !NetPopulation.AssignmentPrefix(work, host, ref result);
            check("Native task workforce: vehicle repair accepts its owner's resident and refuses a host resident",
                accepted && refusedHost, "own=" + accepted + " hostRefused=" + refusedHost);
            var workers = new Workers(); workers.AvailableWorkers.Add(host); workers.AvailableWorkers.Add(far); workers.AvailableWorkers.Add(near);
            NetPopulation.AssignWorkerPrefix(workers, work);
            check("Native task workforce: nearest eligible resident is selected using the task's native position",
                ReferenceEquals(work.Assigned, near), "assigned=" + work.Assigned?.Id);
        }
        finally
        {
            NetPopulation.Import(people); NetPopulation.Active = active; NetPopulation.GuestMode = guest; NetVehicleRepairs.ImportOwners(owners);
        }
    }
    private static void SavedVehicleOwners(Action<string, bool, string> check)
    {
        Dictionary<string, string> owners = NetVehicleRepairs.ExportOwners();
        try
        {
            NetVehicleRepairs.ImportOwners(new Dictionary<string, string> { { "retained-native-car", "p57" } });
            JObject snapshot = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            check("Native task save: abandoned repair vehicle ownership is captured with the native checkpoint sidecar",
                (string)snapshot["VehicleOwners"]?["retained-native-car"] == "p57", snapshot["VehicleOwners"]?.ToString() ?? "missing");
        }
        finally { NetVehicleRepairs.ImportOwners(owners); }
    }
    private static void TaskSaveLifecycle(Action<string, bool, string> check)
    {
        NetCoop.Reset();
        try
        {
            check("Native task save: empty world has no sidecar state", !NetCoop.HasSaveState, "empty world");
            NetVehicleRepairs.ImportOwners(new Dictionary<string, string> { { "retained-task-vehicle", "p57" } });
            check("Native task save: vehicle ownership alone requires a sidecar", NetCoop.HasSaveState, "vehicle-only world");
            check("Native task recovery: an owner with only a vehicle is retained", NetCoop.RecoveryAssetOwners().Contains("p57"), "owner=p57");
            NetVehicleRepairs.Reset();
            NetAreaWorks.Import(new List<NetAreaWorks.SaveData> { new NetAreaWorks.SaveData { Key = "retained-area", Owner = "p58", Type = "ChopTree", Resource = "", Generation = 1 } });
            check("Native task save: a pending native area restore requires a sidecar", NetCoop.HasSaveState, "area-only world");
            check("Native task recovery: an owner with only a pending area task is retained", NetCoop.RecoveryAssetOwners().Contains("p58"), "owner=p58");
            NetVehicleRepairs.ImportOwners(new Dictionary<string, string> { { "retained-task-vehicle", "p57" } });
            var pendingArea = typeof(NetAreaWorks).GetField("Pending", Hidden).GetValue(null);
            var pendingVehicle = (System.Collections.IDictionary)typeof(NetVehicleRepairs).GetField("Pending", Hidden).GetValue(null);
            pendingArea.GetType().GetMethod("Set", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pendingArea,
                new object[] { "late-area", Activator.CreateInstance(typeof(NetAreaWorks).GetNestedType("State", BindingFlags.NonPublic), true) });
            pendingVehicle.Add("late-vehicle", Activator.CreateInstance(typeof(NetVehicleRepairs).GetNestedType("State", BindingFlags.NonPublic), true));
            typeof(NetPatches).GetMethod("ResetRoomTransient", Hidden).Invoke(null, new object[] { true });
            int pendingAreaCount = (int)pendingArea.GetType().GetProperty("Count").GetValue(pendingArea);
            check("Native task disconnect: obsolete incoming state is cleared when the room closes",
                pendingAreaCount == 0 && pendingVehicle.Count == 0, "area=" + pendingAreaCount + " vehicle=" + pendingVehicle.Count);
            check("Native task disconnect: same-world ownership and native task restore survive closure",
                NetVehicleRepairs.ExportOwners().ContainsKey("retained-task-vehicle") && NetAreaWorks.Export().Count == 1, "retain native world state");
            NetCoop.Reset();
            check("Native task world replacement: all previous-world task state is cleared",
                !NetVehicleRepairs.HasSaveState && !NetAreaWorks.HasSaveState, "new world");
        }
        finally { NetCoop.Reset(); }
    }
}
