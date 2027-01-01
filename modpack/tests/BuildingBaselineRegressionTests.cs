using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class BuildingBaselineRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Draft { public string Id { get; set; } }
    private sealed class Work { public float Progress { get; set; } }
    private sealed class Structure : Component
    {
        public string Id;
        public Draft Draft { get; set; }
        public Work BuildWork { get; set; }
        public bool IsDone { get; set; }
        public string GetId() { return Id; }
    }
    private sealed class ObjectsContainer
    {
        public List<Structure> Objects { get; } = new List<Structure>();
    }
    private sealed class GatesContainer
    { public List<Structure> Gates { get; } = new List<Structure>(); }

    public static void Run(Action<string, bool, string> check)
    {
        var savedSync = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetSync).GetFields(Static))
            if (!field.IsInitOnly && !field.IsLiteral) savedSync[field] = field.GetValue(null);
        var savedPatches = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_hosting", "_syncSeeded", "_syncClock", "_syncUrgent", "_baseSnapshot", "_lastSnapshot" })
        {
            FieldInfo field = typeof(NetPatches).GetField(name, Static);
            savedPatches[field] = field.GetValue(null);
        }
        FieldInfo adoptBound = typeof(NetAdopt).GetField("_bound", Static);
        object savedAdopt = adoptBound.GetValue(null);
        var pending = (List<BuildingOp>)typeof(NetPatches).GetField("_carriedOps", Static).GetValue(null);
        var priorPending = new List<BuildingOp>(pending);
        var priorRoom = NetRoom.Snapshot;
        UnityEngine.Object[] priorScenes;
        bool hadScenes = Resources.All.TryGetValue(typeof(Zenject.SceneContext), out priorScenes);
        try
        {
            var objects = new ObjectsContainer();
            for (int i = 0; i < 125; i++)
                objects.Objects.Add(new Structure
                {
                    Id = "before-host-" + i, Draft = new Draft { Id = i % 2 == 0 ? "bld_farmland" : "bld_tower" },
                    IsDone = i != 42, BuildWork = new Work { Progress = i == 42 ? 0.42f : 0f },
                    transform = new Transform { position = new Vector3(i * 2f, 0f, i * 3f) }
                });
            var router = new Gameplay.ObjectOnMap.PlaceableObjectsController { FarmlandsController = objects };
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Gameplay.ObjectOnMap.PlaceableObjectsController)] = router;
            Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache();
            SetSync("_structureType", typeof(Structure));
            SetSync("_objects", typeof(ObjectsContainer).GetProperty("Objects"));
            SetSync("_draft", typeof(Structure).GetProperty("Draft"));
            SetSync("_draftId", typeof(Draft).GetProperty("Id"));
            SetSync("_getId", typeof(Structure).GetMethod("GetId"));
            SetSync("_isDone", typeof(Structure).GetProperty("IsDone"));
            SetSync("_buildWork", typeof(Structure).GetProperty("BuildWork"));
            SetSync("_workProgress", typeof(Work).GetProperty("Progress"));
            SetSync("_transform", typeof(Component).GetProperty("transform"));
            SetSync("_position", typeof(Transform).GetProperty("position"));
            SetSync("_bound", true);
            NetSync.MaxOpsPerMessage = 48;
            pending.Clear(); NetRoom.Reset();
            adoptBound.SetValue(null, false);
            typeof(NetPatches).GetField("_hosting", Static).SetValue(null, true);
            typeof(NetPatches).GetField("_syncSeeded", Static).SetValue(null, false);
            typeof(NetPatches).GetField("_syncClock", Static).SetValue(null, 0f);
            typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0.5f });

            var link = new NativeFixRegressionTests.Link();
            using (var newcomer = new NetSession(NetRole.Client, "baseline-test"))
            {
                newcomer.JoinOn(link, 0); link.Sent.Clear();
                typeof(NetPatches).GetMethod("SendBuildingBaseline", Static)
                    .Invoke(null, new object[] { newcomer });
                var all = new Dictionary<string, BuildingOp>(StringComparer.Ordinal);
                int packets = 0, maxPacket = 0, creates = 0;
                foreach (NetMessage message in link.Sent)
                {
                    if (message.Type != NetMsg.Buildings) continue;
                    List<BuildingOp> ops = NetCmd.DecBuildings(message.Payload);
                    packets++; maxPacket = Math.Max(maxPacket, ops.Count);
                    foreach (BuildingOp op in ops)
                    { if (op.Op == BuildingOp.OpCreate) { creates++; all[op.Key] = op; } }
                }
                check("建筑初始同步：开房前已有的125座放置建筑全部发给新客人",
                    all.Count == 125 && creates == 125 && all.ContainsKey("before-host-0")
                    && all.ContainsKey("before-host-124"),
                    "不能假定客机已有房主存档；实际传输create数=" + creates + "，唯一建筑数=" + all.Count);
                BuildingOp unfinished, finished;
                check("建筑初始同步：保留未完工建筑的进度坐标和已完工状态",
                    all.TryGetValue("before-host-42", out unfinished)
                    && !unfinished.Done && Math.Abs(unfinished.Progress - 0.42f) < 0.001f
                    && unfinished.X == 84f && unfinished.Z == 126f && unfinished.DraftId == "bld_farmland"
                    && all.TryGetValue("before-host-43", out finished) && finished.Done,
                    "首次入房不能丢失开房前的施工状态");
                check("建筑初始同步：超过48座建筑分包发送且没有漏项",
                    packets == 3 && maxPacket <= 48 && creates == 125,
                    "packets=" + packets + " maxPacket=" + maxPacket + " creates=" + creates);

                NetRoom.Add("p7", newcomer); link.Sent.Clear();
                for (int step = 1; step <= 5; step++)
                {
                    objects.Objects[42].BuildWork.Progress = .42f + step * .006f;
                    typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { .5f });
                }
                check("Slow construction accumulates small steps until guests receive progress",
                    link.Sent.Exists(m => m.Type == NetMsg.Buildings && NetCmd.DecBuildings(m.Payload).Exists(op =>
                        op.Op == BuildingOp.OpProgress && op.Key == "before-host-42" && op.Progress >= .44f)),
                    "five 0.6 percentage point steps, updates=" + link.Sent.Count);
                var scan = typeof(NetPatches).GetMethod("SyncBuildings", Static);
                scan.Invoke(null, new object[] { .31f }); scan.Invoke(null, new object[] { .26f });
                link.Sent.Clear();
                objects.Objects[42].BuildWork.Progress = .68f;
                scan.Invoke(null, new object[] { .18f }); scan.Invoke(null, new object[] { .26f });
                check("建筑持续同步：波动帧经过第二个半秒边界，立即送出当前施工进度",
                    link.Sent.Exists(m => m.Type == NetMsg.Buildings && NetCmd.DecBuildings(m.Payload).Exists(op =>
                        op.Op == BuildingOp.OpProgress && op.Key == "before-host-42" && op.Progress >= .67f)),
                    "updates=" + link.Sent.Count);
                link.Sent.Clear();
                objects.Objects[42].IsDone = true;
                typeof(NetPatches).GetField("_syncClock", Static).SetValue(null, .11f);
                MethodInfo urgent = typeof(NetPatches).GetMethod("RequestUrgentBuildingSync", Static);
                if (urgent != null) urgent.Invoke(null, null);
                typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0f });
                check("建筑持续同步：已接受的经营指令不必再等完整半秒扫描周期",
                    urgent != null && link.Sent.Exists(m => m.Type == NetMsg.Buildings
                        && NetCmd.DecBuildings(m.Payload).Exists(op =>
                            op.Key == "before-host-42" && op.Op == BuildingOp.OpComplete)),
                    "urgent=" + (urgent != null) + " updates=" + link.Sent.Count);
                link.Sent.Clear();
                for (int i = 0; i < 1000; i++)
                    objects.Objects.Add(new Structure
                    {
                        Id = "burst-" + i, Draft = new Draft { Id = "bld_tower" },
                        BuildWork = new Work { Progress = 0.1f },
                        transform = new Transform { position = new Vector3(i * 4f, 0f, i * 5f) }
                    });
                typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0.5f });
                Structure removed = objects.Objects[objects.Objects.Count - 1];
                objects.Objects.RemoveAt(objects.Objects.Count - 1);
                Structure completed = objects.Objects[objects.Objects.Count - 1];
                completed.IsDone = true;
                for (int tick = 0; tick < 30; tick++)
                    typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0.5f });
                var received = new Dictionary<string, BuildingOp>(StringComparer.Ordinal);
                maxPacket = 0; bool removalSent = false;
                foreach (NetMessage message in link.Sent)
                {
                    if (message.Type != NetMsg.Buildings) continue;
                    List<BuildingOp> ops = NetCmd.DecBuildings(message.Payload);
                    maxPacket = Math.Max(maxPacket, ops.Count);
                    foreach (BuildingOp op in ops)
                    {
                        if (op.Op == BuildingOp.OpCreate) received[op.Key] = op;
                        else if (op.Op == BuildingOp.OpRemove)
                        { received.Remove(op.Key); removalSent |= op.Key == removed.Id; }
                        else if (op.Op == BuildingOp.OpComplete && received.ContainsKey(op.Key))
                            received[op.Key].Done = true;
                    }
                }
                check("建筑持续同步：一千座建筑突发更新分批送达且不被队列上限永久丢弃",
                    received.Count == 999 && maxPacket <= 48 && pending.Count == 0,
                    "received=" + received.Count + " maxPacket=" + maxPacket + " pending=" + pending.Count);
                BuildingOp completedCopy;
                check("建筑持续同步：排队期间的完工和拆除仍保留最终状态",
                    removalSent && !received.ContainsKey(removed.Id)
                    && received.TryGetValue(completed.Id, out completedCopy) && completedCopy.Done,
                    "积压更新不能漏掉拆除，也不能让完工先于对应创建生效");
                var gates = new GatesContainer();
                var gate = new Structure { Id = "native-gate", Draft = new Draft { Id = "bld_gate" },
                    BuildWork = new Work { Progress = 0.3f }, transform = new Transform { position = new Vector3(8f, 0f, 9f) } };
                gates.Gates.Add(gate); router.GatesController = gates; link.Sent.Clear();
                typeof(NetPatches).GetMethod("SendBuildingBaseline", Static).Invoke(null, new object[] { newcomer });
                bool gateCreated = false;
                foreach (NetMessage packet in link.Sent)
                    if (packet.Type == NetMsg.Buildings)
                        foreach (BuildingOp op in NetCmd.DecBuildings(packet.Payload))
                            gateCreated |= op.Key == gate.Id && op.Op == BuildingOp.OpCreate && !op.Done && op.Progress == 0.3f;
                check("建筑初始同步：原生仅有Gates集合的大门完整保留创建及施工进度", gateCreated,
                    "GatesController does not implement IObjectsContainer");
                typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0.5f }); link.Sent.Clear();
                gate.IsDone = true;
                typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0.5f });
                gates.Gates.Clear();
                typeof(NetPatches).GetMethod("SyncBuildings", Static).Invoke(null, new object[] { 0.5f });
                bool gateCompleted = false, gateRemoved = false;
                foreach (NetMessage packet in link.Sent)
                    if (packet.Type == NetMsg.Buildings)
                        foreach (BuildingOp op in NetCmd.DecBuildings(packet.Payload))
                            if (op.Key == gate.Id) { gateCompleted |= op.Op == BuildingOp.OpComplete; gateRemoved |= op.Op == BuildingOp.OpRemove; }
                check("建筑持续同步：原生大门完工和拆除事件均送达客机", gateCompleted && gateRemoved,
                    "completed=" + gateCompleted + " removed=" + gateRemoved);
            }
        }
        finally
        {
            foreach (var pair in savedSync) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in savedPatches) pair.Key.SetValue(null, pair.Value);
            adoptBound.SetValue(null, savedAdopt);
            pending.Clear(); pending.AddRange(priorPending);
            NetRoom.Reset();
            foreach (var entry in priorRoom) NetRoom.Add(entry.Owner, entry.Session);
            if (hadScenes) Resources.All[typeof(Zenject.SceneContext)] = priorScenes;
            else Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
        }
    }

    private static void SetSync(string name, object value)
    { typeof(NetSync).GetField(name, Static).SetValue(null, value); }
}

namespace Gameplay.ObjectOnMap
{
    public sealed class PlaceableObjectsController
    {
        public object FarmlandsController;
        public object MinefieldController;
        public object FishermanStructureController;
        public object ClayPitStructureController;
        public object TowersController;
        public object WallsController;
        public object GatesController;
        public object ElectricController;
    }
}
