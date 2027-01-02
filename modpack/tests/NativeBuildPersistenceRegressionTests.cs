using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

public static class NativeBuildPersistenceRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private sealed class TextureManager
    {
        public int Refreshes;
        public void RequestBuildingsTexture() { Refreshes++; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        TextureRefreshBatch(check);
        Case(check, "Native build placement: controller initialization and native placement register the tower for native saving", delegate(Fixture f)
        {
            NativeStructure made = f.Start("placed-tower", 12f, 30f);
            return f.Towers.Towers.Count == 1 && object.ReferenceEquals(f.Towers.Towers[0], made)
                && made.SetDraftCalls == 1 && made.Placements == 1
                && made.Draft != null && made.Draft.Id == "bld_tower"
                && made.StateMachine.ChangeCalls == 1;
        });
        Case(check, "Native build stable creation: an empty factory identity becomes serializable before ownership is bound", delegate(Fixture f)
        {
            NativeStructure made = f.Start("", 12f, 30f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            string savedKey = (string)paper["Seats"]["p1"]["Jobs"][0]["StructureKey"];
            return !string.IsNullOrEmpty(made.Id) && made.Id != "instance-ephemeral"
                && savedKey == made.Id && NetCoop.StructureOwner(made.Id) == "p1"
                && NetCoop.StructureOwner("instance-ephemeral") == null;
        });
        Case(check, "Native build initialization failure: a failed native blueprint cannot report a successful job", delegate(Fixture f)
        {
            NativeStructure failed = f.Restored("failed-tower", 12f, 30f, 0f);
            failed.FailDraft = true;
            string error = f.StartRaw(failed, 12f, 30f);
            return error != null && NetCoop.Jobs.Count == 0 && NetBuild.SiteCount == 0
                && f.Towers.Towers.Count == 0;
        });
        Case(check, "Native build placement failure: a rejected placement does not leave an orphan site or claim", delegate(Fixture f)
        {
            NativeStructure failed = f.Restored("failed-tower", 12f, 30f, 0f);
            failed.FailPlacement = true;
            string error = f.StartRaw(failed, 12f, 30f);
            return error != null && NetCoop.Jobs.Count == 0 && NetBuild.SiteCount == 0
                && !GameBridge.Alive(failed) && f.Towers.Towers.Count == 0
                && NetCoop.StructureOwner("failed-tower") == null;
        });
        Case(check, "Native build replicas: internally materialized towers cannot issue a second player construction order", delegate(Fixture f)
        {
            int orders = 0;
            NetNative.ShouldRoute = delegate { return true; };
            NetNative.OrderBuild = delegate { orders++; };
            NativeStructure replica = f.Restored("replica-tower", 12f, 30f, 0f);
            int handle = f.Replica(replica, 12f, 30f);
            return handle > 0 && replica.Placements == 1 && orders == 0
                && f.Towers.Towers.Count == 1;
        });
        Case(check, "Native build materialization failure: a failed internal placement cannot suppress the next real player order", delegate(Fixture f)
        {
            int orders = 0;
            NetNative.ShouldRoute = delegate { return true; };
            NetNative.OrderBuild = delegate { orders++; };
            NativeStructure failed = f.Restored("failed-replica", 12f, 30f, 0f);
            failed.FailPlacement = true;
            int handle = f.Replica(failed, 12f, 30f);
            NativeStructure player = f.Restored("player-tower", 40f, 60f, 0f);
            NetNative.OnPlaced(player, true);
            return handle == 0 && orders == 1 && NetBuild.SiteCount == 0;
        });
        Case(check, "Native build fast construction: native completion without a BuildWork retires the real queued job", delegate(Fixture f)
        {
            NativeStructure instant = f.Restored("instant-tower", 12f, 30f, 0f);
            instant.FastBuild = true;
            string error = f.StartRaw(instant, 12f, 30f);
            NetCoop.CompleteNative(NetBuild.Tick(1f));
            return error == null && instant.Done && instant.BuildWork == null
                && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0;
        });
        Case(check, "Native paid legacy completion: native placement completes once with saved geometry and no second resource payment", delegate(Fixture f)
        {
            NativeStructure made = f.Restored("legacy-paid-tower", 12f, 30f, 0f);
            f.PrepareCommand(made);
            var wood = Gameplay.GameResources.ResourceID.res_wood;
            f.Rooms.Container.Resources[wood] = 37f;
            string error = CompletePaidLegacy("bld_tower", NetKinds.Tower, 12f, 30f, 137f, 0.7f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            return error == null && made.BuildImmediatelyCalls == 1 && made.Done && made.BuildWork.Done
                && made.BuildWork.Cost == 0 && f.Rooms.Container.GetResourceQuantity(wood) == 37f
                && made.Placements == 1 && Near(made.PlacementRotation, 137f)
                && Near(made.PlacementScaleX, 0.7f) && f.Towers.Towers.Count == 1
                && object.ReferenceEquals(f.Towers.Towers[0], made)
                && object.ReferenceEquals(made.Purse, f.Rooms)
                && object.ReferenceEquals(made.BuildWork.Purse, f.Rooms)
                && NetCoop.StructureOwner(made.Id) == "p1"
                && (string)paper["Structures"][made.Id] == "p1"
                && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0;
        });
        Case(check, "Native paid legacy failure: a native completion exception removes its new site and claim", delegate(Fixture f)
        {
            NativeStructure failed = f.Restored("legacy-failed-tower", 12f, 30f, 0f);
            failed.FailBuildImmediately = true;
            f.PrepareCommand(failed);
            string error = CompletePaidLegacy("bld_tower", NetKinds.Tower, 12f, 30f, 137f, 0.7f);
            return error != null && failed.Placements == 1 && failed.BuildImmediatelyCalls == 1
                && !GameBridge.Alive(failed) && NetCoop.StructureOwner(failed.Id) == null
                && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0;
        });
        Case(check, "Native paid legacy wallet failure: an already-completed new object cannot remain after storage adoption fails", delegate(Fixture f)
        {
            NativeStructure failed = f.Restored("legacy-wallet-failed-tower", 12f, 30f, 0f);
            f.PrepareCommand(failed);
            f.Rooms.FailAdopt = true;
            string error = CompletePaidLegacy("bld_storage_tower", NetKinds.Tower, 12f, 30f, 137f, 0.7f);
            return error != null && failed.Done && failed.BuildImmediatelyCalls == 1
                && !GameBridge.Alive(failed) && NetCoop.StructureOwner(failed.Id) == null
                && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0;
        });
        Case(check, "Native paid legacy partial wallet failure: a rejected stockroom leaves no membership, capacity or event subscription", delegate(Fixture f)
        {
            NativeStructure failed = f.Restored("legacy-partial-wallet-tower", 12f, 30f, 0f);
            f.PrepareCommand(failed);
            f.Rooms.FailAfterAdopt = true;
            string error = CompletePaidLegacy("bld_storage_tower", NetKinds.Tower, 12f, 30f, 137f, 0.7f);
            return error != null && failed.Done && !GameBridge.Alive(failed)
                && f.Rooms.MemberCount == 0 && f.Rooms.Capacity == 0
                && f.Rooms.Recalculations >= 2 && failed.StructureResourceContainer.ListenerCount == 0
                && NetCoop.StructureOwner(failed.Id) == null && NetBuild.SiteCount == 0;
        });
        Case(check, "Native wallet adoption retry: a pre-existing stockroom keeps its membership and event when a later call fails", delegate(Fixture f)
        {
            NativeStructure existing = f.Restored("existing-stockroom", 12f, 30f, 1f);
            existing.Draft.HasStorageModule = existing.Draft.IsStockroom = true;
            f.Rooms.TryAddStockroom(existing);
            f.Rooms.FailAdopt = true;
            return !NetTreasury.AdoptStockroom(existing) && f.Rooms.MemberCount == 1
                && f.Rooms.Capacity == 10 && existing.StructureResourceContainer.ListenerCount == 1
                && f.Rooms.Recalculations == 1 && GameBridge.Alive(existing);
        });
        Case(check, "Native paid legacy input: invalid geometry is refused before creating or placing an object", delegate(Fixture f)
        {
            if (typeof(NetBuild).GetMethod("CompletePaidLegacy") == null) return false;
            NativeStructure made = f.Restored("legacy-invalid-tower", 12f, 30f, 0f);
            f.PrepareCommand(made);
            return CompletePaidLegacy("bld_tower", NetKinds.Tower, 12f, 30f, float.NaN, 1f) != null
                && made.Placements == 0 && made.BuildImmediatelyCalls == 0
                && f.Towers.Towers.Count == 0 && NetCoop.StructureOwner(made.Id) == null
                && NetBuild.SiteCount == 0;
        });
        Case(check, "Native paid legacy loading: native restoration must finish before a paid shadow job can materialize", delegate(Fixture f)
        {
            if (typeof(NetBuild).GetMethod("CompletePaidLegacy") == null) return false;
            NativeStructure made = f.Restored("legacy-loading-tower", 12f, 30f, 0f);
            f.PrepareCommand(made);
            Ifz.SaveHandler.LoadingData = true;
            string error = CompletePaidLegacy("bld_tower", NetKinds.Tower, 12f, 30f, 137f, 0.7f);
            return error != null && made.Placements == 0 && made.BuildImmediatelyCalls == 0
                && f.Towers.Towers.Count == 0 && NetCoop.StructureOwner(made.Id) == null
                && NetBuild.SiteCount == 0;
        });
        Case(check, "Native destroyed construction: its HUD job and claim retire without reporting a completed building", delegate(Fixture f)
        {
            NativeStructure destroyed = f.Start("destroyed-tower", 12f, 30f);
            int handle = NetCoop.Jobs[0].Handle;
            UnityEngine.Object.Destroy(destroyed);
            List<int> finished = NetBuild.Tick(1f);
            MethodInfo drain = typeof(NetBuild).GetMethod("DrainRetired");
            MethodInfo retire = typeof(NetCoop).GetMethod("RetireNative");
            if (drain == null || retire == null) return false;
            IList<int> retired = drain.Invoke(null, null) as IList<int>;
            retire.Invoke(null, new object[] { retired });
            IList<int> again = drain.Invoke(null, null) as IList<int>;
            return finished.Count == 0 && retired != null && retired.Count == 1
                && retired[0] == handle && again != null && again.Count == 0
                && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0
                && NetCoop.StructureOwner("destroyed-tower") == null;
        });
        Case(check, "Native cancelled construction: a demolished native site retires instead of waiting forever", delegate(Fixture f)
        {
            NativeStructure cancelled = f.Start("cancelled-tower", 12f, 30f);
            cancelled.Demolished = true;
            List<int> finished = NetBuild.Tick(1f);
            MethodInfo drain = typeof(NetBuild).GetMethod("DrainRetired");
            MethodInfo retire = typeof(NetCoop).GetMethod("RetireNative");
            if (drain == null || retire == null) return false;
            IList<int> retired = drain.Invoke(null, null) as IList<int>;
            retire.Invoke(null, new object[] { retired });
            return finished.Count == 0 && retired != null && retired.Count == 1
                && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0
                && NetCoop.StructureOwner("cancelled-tower") == null;
        });
        Case(check, "Current game construction: a living rubble site retires its job and claim without completion", delegate(Fixture f)
        {
            NativeStructure rubble = f.Start("rubble-tower", 12f, 30f);
            rubble.Rubble = true;
            List<int> finished = NetBuild.Tick(1f);
            NetCoop.RetireNative(NetBuild.DrainRetired());
            return GameBridge.Alive(rubble) && finished.Count == 0 && NetBuild.SiteCount == 0
                && NetCoop.Jobs.Count == 0 && NetCoop.StructureOwner(rubble.Id) == null;
        });
        Case(check, "Current game construction load: a restored rubble site cannot resume construction", delegate(Fixture f)
        {
            f.Start("saved-rubble-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            NativeStructure rubble = f.Restored("saved-rubble-tower", 12f, 30f, 0.4f);
            rubble.Rubble = true;
            f.Load(paper, rubble);
            NetCoop.TickJobs(100f, null);
            return GameBridge.Alive(rubble) && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0
                && NetCoop.StructureOwner(rubble.Id) == null;
        });
        Case(check, "Native cancelled work: the game's Empty state retires its job without a success notice", delegate(Fixture f)
        {
            NativeStructure cancelled = f.Start("empty-tower", 12f, 30f);
            cancelled.StateMachine.State.StateType = NativeStateType.Empty;
            List<int> finished = NetBuild.Tick(1f);
            NetCoop.RetireNative(NetBuild.DrainRetired());
            return finished.Count == 0 && NetCoop.Jobs.Count == 0 && NetBuild.SiteCount == 0
                && NetCoop.StructureOwner("empty-tower") == null;
        });
        Case(check, "Native construction geometry: placement receives yaw and fractional wall length before committing", delegate(Fixture f)
        {
            NativeStructure tower = f.Restored("geometry-tower", 12f, 30f, 0f);
            string error = f.StartGeometry(tower, NetKinds.Tower, 135f, 0.45f);
            if (error != null || tower.Placements != 1 || !Near(tower.PlacementRotation, 135f)
                || !Near(tower.PlacementScaleX, 0.45f)) return false;
            Gameplay.Rebuilding.Walls.Wall wall = new Gameplay.Rebuilding.Walls.Wall { Id = "geometry-wall" };
            wall.transform.position = new UnityEngine.Vector3(20f, 0f, 30f);
            error = f.StartGeometry(wall, NetKinds.Wall, 73f, 1.2f);
            return error == null && wall.Placements == 1 && Near(wall.PlacementRotation, 73f)
                && Near(wall.PlacementScaleX, 1.2f) && Near(f.WallFactory.LastRotation, 73f);
        });
        Case(check, "Native construction geometry save: the real job retains yaw and scale through sidecar loading", delegate(Fixture f)
        {
            NativeStructure tower = f.Restored("saved-geometry", 12f, 30f, 0f);
            if (f.StartGeometry(tower, NetKinds.Tower, 135f, 0.45f) != null) return false;
            string paper = NetCoop.CaptureSaveSnapshot();
            JToken job = JObject.Parse(paper)["Seats"]["p1"]["Jobs"][0];
            if (job["Rotation"] == null || job["ScaleX"] == null
                || !Near((float)job["Rotation"], 135f) || !Near((float)job["ScaleX"], 0.45f)) return false;
            NativeStructure restored = f.Restored("saved-geometry", 12f, 30f, 0.5f);
            restored.transform.rotation = UnityEngine.Quaternion.Euler(0f, 135f, 0f);
            restored.transform.localScale = new UnityEngine.Vector3(0.45f, 1f, 1f);
            f.Load(paper, restored);
            NetCoop.TickJobs(100f, null);
            return NetCoop.Jobs.Count == 1 && Near(Field(NetCoop.Jobs[0], "Rotation"), 135f)
                && Near(Field(NetCoop.Jobs[0], "ScaleX"), 0.45f)
                && Near(restored.transform.rotation.eulerAngles.y, 135f)
                && Near(restored.transform.localScale.x, 0.45f);
        });
        Case(check, "Native construction geometry input: invalid transforms cannot create a native object or job", delegate(Fixture f)
        {
            NativeStructure invalid = f.Restored("invalid-geometry", 12f, 30f, 0f);
            MethodInfo api = typeof(NetCoop).GetMethod("StartBuild");
            if (api.GetParameters().Length != 9) return false;
            return f.StartGeometry(invalid, NetKinds.Tower, float.NaN, 1f) != null
                && f.StartGeometry(invalid, NetKinds.Tower, 0f, 0f) != null
                && f.StartGeometry(invalid, NetKinds.Tower, 0f, 1001f) != null
                && invalid.Placements == 0 && f.Towers.Towers.Count == 0 && NetCoop.Jobs.Count == 0;
        });
        Case(check, "Native replica geometry: new replicas commit correctly and existing previews accept host geometry", delegate(Fixture f)
        {
            NativeStructure replica = f.Restored("geometry-replica", 12f, 30f, 0f);
            int handle = f.ReplicaGeometry(replica, 120f, 0.6f);
            MethodInfo apply = typeof(NetBuild).GetMethod("ApplyReplicaGeometry");
            if (handle == 0 || apply == null || replica.Placements != 1
                || !Near(replica.PlacementRotation, 120f) || !Near(replica.PlacementScaleX, 0.6f)) return false;
            apply.Invoke(null, new object[] { handle, 75f, 0.8f });
            bool corrected = Near(replica.transform.rotation.eulerAngles.y, 75f)
                && Near(replica.transform.localScale.x, 0.8f);
            apply.Invoke(null, new object[] { handle, float.PositiveInfinity, -1f });
            return corrected && Near(replica.transform.rotation.eulerAngles.y, 75f)
                && Near(replica.transform.localScale.x, 0.8f) && replica.Placements == 1;
        });
        Case(check, "Native cursor geometry: a real placement forwards yaw and wall scale on the authoritative callback", delegate(Fixture f)
        {
            FieldInfo callback = typeof(NetNative).GetField("OrderBuildGeometry");
            if (callback == null) return false;
            int calls = 0, oldCalls = 0; float yaw = 0f, scale = 0f;
            callback.SetValue(null, new Action<string, string, float, float, float, float>(
                delegate(string draft, string kind, float x, float z, float rotation, float scaleX)
                { calls++; yaw = rotation; scale = scaleX; }));
            NetNative.ShouldRoute = delegate { return true; };
            NetNative.OrderBuild = delegate { oldCalls++; };
            NativeStructure player = f.Restored("player-geometry", 12f, 30f, 0f);
            player.transform.rotation = UnityEngine.Quaternion.Euler(0f, 137f, 0f);
            player.transform.localScale = new UnityEngine.Vector3(0.7f, 1f, 1f);
            NetNative.OnPlaced(player, true);
            return calls == 1 && oldCalls == 0 && Near(yaw, 137f) && Near(scale, 0.7f);
        });
        Case(check, "Native geometry scan and diff: both the native snapshot and a create op preserve yaw and segment scale", delegate(Fixture f)
        {
            NativeStructure native = f.Restored("scan-geometry", 12f, 30f, 0f);
            native.transform.rotation = UnityEngine.Quaternion.Euler(0f, 137f, 0f);
            native.transform.localScale = new UnityEngine.Vector3(0.7f, 1f, 1f);
            WorldBuilding record = f.Describe(native);
            if (record == null || !Near(Field(record, "Rotation"), 137f)
                || !Near(Field(record, "ScaleX"), 0.7f)) return false;
            List<BuildingOp> ops = NetSync.Diff(new List<WorldBuilding>(), new List<WorldBuilding> { record });
            return ops.Count == 1 && ops[0].Op == BuildingOp.OpCreate
                && Near(ops[0].Rotation, 137f) && Near(Field(ops[0], "ScaleX"), 0.7f);
        });
        Case(check, "Native replica identity: host key confirmation also updates the native ID used by ownership and targeting", delegate(Fixture f)
        {
            NativeStructure replica = f.Restored("guest-local-id", 12f, 30f, 0f);
            int handle = f.Replica(replica, 12f, 30f);
            NetBuild.MapKey("host-stable-id", handle);
            return handle != 0 && replica.GetId() == "host-stable-id"
                && NetBuild.KeyedHandle("host-stable-id") == handle && f.Towers.Towers.Count == 1
                && object.ReferenceEquals(f.Towers.Towers[0], replica);
        });
        Case(check, "Native preview command identity: a nearby foreign create cannot consume a pending local command", delegate(Fixture f)
        {
            NativeStructure preview = f.Restored("preview-local", 12f, 30f, 0f);
            int handle = f.Replica(preview, 12f, 30f);
            NetPredict.Remember("bld_tower", 12f, 30f, handle);
            if (!BindRequest(101, handle)) return false;
            bool unrelated = NetPredict.Adopt(new BuildingOp
            { Op = BuildingOp.OpCreate, Key = "foreign-tower", DraftId = "bld_tower", X = 12.1f, Z = 30f });
            if (unrelated || NetPredict.PendingCount != 1 || !Ack(101, true, "host-mine")) return false;
            return NetPredict.PendingCount == 0 && NetBuild.KeyedHandle("host-mine") == handle
                && NetBuild.KeyedHandle("foreign-tower") == 0 && GameBridge.Alive(preview);
        });
        Case(check, "Native build command ACK: a successful real command returns its exact host structure identity", delegate(Fixture f)
        {
            NativeStructure made = f.Restored("command-host-key", 12f, 30f, 0f);
            f.PrepareCommand(made);
            NetMessage result = NetCmd.Execute(NetCmd.EncBuild("bld_tower", NetKinds.Tower, 12f, 30f, 123),
                new NetCmd.Env { Coop = new CoopEnv() });
            NetReader reader = new NetReader(result.Payload);
            bool accepted = reader.U16() == 123 && reader.Bool();
            reader.Text();
            string key = reader.HasMore() ? reader.Text() : null;
            return accepted && key == made.Id && key == "command-host-key"
                && NetCoop.Jobs.Count == 1 && made.Placements == 1;
        });
        using (var seat = new FullAuditGuestAuthorityRegressionTests.Fixture())
        {
            seat.Synchronize();
            Case(check, "Native build order: only successful construction accelerates the building update", delegate(Fixture f)
            {
                typeof(NetPatches).GetField("_syncSeeded", Static).SetValue(null, true);
                FieldInfo urgent = typeof(NetPatches).GetField("_syncUrgent", Static);
                urgent.SetValue(null, false);
                bool? refused = seat.Send(NetCmd.EncBuild("", NetKinds.Tower, 12f, 30f, 124));
                if (refused != false || (bool)urgent.GetValue(null))
                    throw new InvalidOperationException("invalid draft ack=" + refused + " urgent=" + urgent.GetValue(null));
                NativeStructure made = f.Restored("expedited-tower", 12f, 30f, 0f);
                f.PrepareCommand(made);
                bool? accepted = seat.Send(NetCmd.EncBuild("bld_tower", NetKinds.Tower, 12f, 30f, 125));
                if (accepted == true && made.Placements == 1 && NetCoop.StructureOwner(made.Id) == seat.Owner
                    && (bool)urgent.GetValue(null)) return true;
                var reply = seat.Link.Sent.FindLast(m => m.Type == NetMsg.CmdResult);
                string detail = "no result";
                if (reply != null)
                {
                    var reader = new NetReader(reply.Payload);
                    detail = reader.U16() + ":" + reader.Bool() + ":" + reader.Text();
                }
                throw new InvalidOperationException(detail + " placements=" + made.Placements + " seat=" + seat.Owner
                    + " owner=" + NetCoop.StructureOwner(made.Id) + " urgent=" + urgent.GetValue(null));
            });
        }
        Case(check, "Native preview command ordering: reversed acknowledgements bind each exact local structure", delegate(Fixture f)
        {
            NativeStructure first = f.Restored("first-preview", 12f, 30f, 0f);
            int firstHandle = f.Replica(first, 12f, 30f);
            NetPredict.Remember("bld_tower", 12f, 30f, firstHandle);
            NativeStructure second = f.Restored("second-preview", 13f, 30f, 0f);
            int secondHandle = f.Replica(second, 13f, 30f);
            NetPredict.Remember("bld_tower", 13f, 30f, secondHandle);
            if (!BindRequest(101, firstHandle) || !BindRequest(102, secondHandle)
                || !Ack(102, true, "host-second") || !Ack(101, true, "host-first")) return false;
            return NetBuild.KeyedHandle("host-first") == firstHandle
                && NetBuild.KeyedHandle("host-second") == secondHandle
                && NetPredict.PendingCount == 0 && GameBridge.Alive(first) && GameBridge.Alive(second);
        });
        Case(check, "Native reconnect: outstanding previews are removed while confirmed replicas survive transport reset", delegate(Fixture f)
        {
            NativeStructure pending = f.Restored("preview", 12f, 30f, 0f), kept = f.Restored("confirmed", 22f, 30f, 0f);
            NetPredict.Remember("bld_tower", 12f, 30f, f.Replica(pending, 12f, 30f));
            NetBuild.MapKey("confirmed", f.Replica(kept, 22f, 30f));
            NetPredict.Reset();
            return !GameBridge.Alive(pending) && GameBridge.Alive(kept) && NetBuild.SiteCount == 1;
        });
        Case(check, "Native reconnect: pending adaptations roll back on disconnect and confirmed ones stay", delegate(Fixture f)
        {
            NativeStructure pending = f.Restored("pending-adapt", 12f, 30f, 0f);
            NativeStructure kept = f.Restored("confirmed-adapt", 22f, 30f, 0f);
            NativeDraft original = pending.Draft, confirmed = new NativeDraft();
            MethodInfo track = typeof(NetNative).GetMethod("TrackOrRollbackAdoption", Static);
            track.Invoke(null, new object[] { (ushort)701, new NetAdopt.NativeMutation(pending, "p1") });
            track.Invoke(null, new object[] { (ushort)702, new NetAdopt.NativeMutation(kept, "p1") });
            pending.SetDraft(new NativeDraft()); kept.SetDraft(confirmed);
            NetNative.OnAdoptResult(702, true);
            typeof(NetPatches).GetMethod("ResetRoomTransient", Static).Invoke(null, new object[] { false });
            return ReferenceEquals(pending.Draft, original) && ReferenceEquals(kept.Draft, confirmed);
        });
        Case(check, "Native construction: replicated work updates the in-world appearance without completing the site", delegate(Fixture f)
        {
            NativeStructure site = f.Restored("in-progress", 12f, 30f, 0f);
            int handle = f.Replica(site, 12f, 30f);
            return NetBuild.SetReplicaProgress(handle, .45f) && site.BuildWork.Progress == .45f
                && site.VisibleProgress == .45f && !site.IsDone && site.BuildImmediatelyCalls == 0;
        });
        Case(check, "Native reconnect: only replicas missing from a complete baseline are retired", delegate(Fixture f)
        {
            NativeStructure old = f.Restored("old", 12f, 30f, 0f), active = f.Restored("active", 22f, 30f, 0f);
            NativeStructure city = f.Restored("city", 32f, 30f, 0f);
            NetBuild.MapKey("old", f.Replica(old, 12f, 30f));
            int kept = f.Replica(active, 22f, 30f);
            NetBuild.MapKey("active", kept);
            NetBuild.BeginReplicaBaseline();
            NetBuild.MapKey("active", kept);
            if (!GameBridge.Alive(old)) return false;
            NetBuild.CompleteReplicaBaseline();
            return !GameBridge.Alive(old) && GameBridge.Alive(active) && GameBridge.Alive(city)
                && NetBuild.KeyedHandle("old") == 0 && NetBuild.KeyedHandle("active") == kept
                && NetBuild.FinishReplica(kept) && NetBuild.FinishReplica(kept) && active.BuildImmediatelyCalls == 1;
        });
        Case(check, "Native preview command refusal: rejection removes only that exact preview immediately", delegate(Fixture f)
        {
            NativeStructure first = f.Restored("first-preview", 12f, 30f, 0f);
            int firstHandle = f.Replica(first, 12f, 30f);
            NetPredict.Remember("bld_tower", 12f, 30f, firstHandle);
            NativeStructure second = f.Restored("second-preview", 13f, 30f, 0f);
            int secondHandle = f.Replica(second, 13f, 30f);
            NetPredict.Remember("bld_tower", 13f, 30f, secondHandle);
            if (!BindRequest(101, firstHandle) || !BindRequest(102, secondHandle)
                || !Ack(101, false, null) || !Ack(999, false, null)) return false;
            return !GameBridge.Alive(first) && GameBridge.Alive(second)
                && NetPredict.PendingCount == 1 && NetBuild.SiteCount == 1;
        });
        Case(check, "Native preview broadcast ordering: a create received before its ACK leaves one authoritative structure", delegate(Fixture f)
        {
            NativeStructure preview = f.Restored("preview-local", 12f, 30f, 0f);
            int previewHandle = f.Replica(preview, 12f, 30f);
            NetPredict.Remember("bld_tower", 12f, 30f, previewHandle);
            if (!BindRequest(101, previewHandle)) return false;
            NativeStructure authoritative = f.Restored("host-view", 12f, 30f, 0.6f);
            int hostHandle = f.Replica(authoritative, 12f, 30f);
            NetBuild.MapKey("host-mine", hostHandle);
            if (!Ack(101, true, "host-mine")) return false;
            return NetPredict.PendingCount == 0 && !GameBridge.Alive(preview)
                && GameBridge.Alive(authoritative) && NetBuild.SiteCount == 1
                && NetBuild.KeyedHandle("host-mine") == hostHandle;
        });
        Case(check, "Native cursor request callback: the command receives the exact registered preview handle", delegate(Fixture f)
        {
            FieldInfo callback = typeof(NetNative).GetField("OrderBuildRequest");
            if (callback == null) return false;
            int calls = 0, handle = 0, oldCalls = 0;
            callback.SetValue(null, new Action<string, string, float, float, float, float, int>(
                delegate(string draft, string kind, float x, float z, float yaw, float scale, int localHandle)
                { calls++; handle = localHandle; }));
            NetNative.ShouldRoute = delegate { return true; };
            NetNative.OrderBuild = delegate { oldCalls++; };
            NetNative.RegisterLocal = delegate { return 77; };
            NetNative.OnPlaced(f.Restored("request-player", 12f, 30f, 0f), true);
            return calls == 1 && handle == 77 && oldCalls == 0;
        });
        Case(check, "Native construction work failure: a live site keeps its job and retries on the next tick", delegate(Fixture f)
        {
            NativeStructure live = f.Start("live-tower", 12f, 30f);
            live.BuildWork.FailRead = true;
            List<int> failed = NetBuild.Tick(1f);
            bool held = failed.Count == 0 && NetBuild.SiteCount == 1 && NetCoop.Jobs.Count == 1;
            live.BuildWork.FailRead = false;
            live.Done = live.BuildWork.Done = true;
            List<int> finished = NetBuild.Tick(1f);
            NetCoop.CompleteNative(finished);
            return held && finished.Count == 1 && NetBuild.SiteCount == 0 && NetCoop.Jobs.Count == 0;
        });
        Case(check, "Native wall placement timing: the installed commit hook runs after StartBuilding assigns the draft", delegate(Fixture f)
        {
            int orders = 0;
            NetNative.ShouldRoute = delegate { return true; };
            NetNative.OrderBuild = delegate { orders++; };
            typeof(NetNative).GetMethod("BindPartialCursor", Static).Invoke(null, null);
            FieldInfo hook = typeof(NetNative).GetField("_wallBuild", Static)
                ?? typeof(NetNative).GetField("_wallCreate", Static);
            MethodInfo target = hook == null ? null : hook.GetValue(null) as MethodInfo;
            Gameplay.Rebuilding.Walls.Wall wall = new Gameplay.Rebuilding.Walls.WallFactory()
                .Create(null, new UnityEngine.Vector3(12f, 0f, 30f), UnityEngine.Quaternion.identity, false);
            bool previewHasNoDraft = wall.Draft == null;
            wall.StartBuilding(new NativeDraft { Kind = "Wall" });
            InvokeWallPost(wall);
            return target != null && target.DeclaringType == typeof(Gameplay.Rebuilding.Walls.Wall)
                && target.Name == "StartBuilding" && previewHasNoDraft && orders == 1;
        });
        Case(check, "Native wall orders: generated walls and native save restoration never issue player orders", delegate(Fixture f)
        {
            int orders = 0;
            NetNative.ShouldRoute = delegate { return true; };
            NetNative.OrderBuild = delegate { orders++; };
            Gameplay.Rebuilding.Walls.Wall wall = new Gameplay.Rebuilding.Walls.Wall { IsGenerated = true };
            wall.StartBuilding(new NativeDraft { Kind = "Wall" });
            InvokeWallPost(wall);
            bool generatedIgnored = orders == 0;
            wall.IsGenerated = false;
            Ifz.SaveHandler.LoadingData = true;
            InvokeWallPost(wall);
            bool loadingIgnored = orders == 0;
            Ifz.SaveHandler.LoadingData = false;
            InvokeWallPost(wall);
            return generatedIgnored && loadingIgnored && orders == 1;
        });
        Case(check, "Native build save: real StartBuild persists structure identity instead of a process handle", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            JToken job = paper["Seats"]["p1"]["Jobs"][0];
            return (string)job["StructureKey"] == "saved-tower"
                && (job["Handle"] == null || (int)job["Handle"] == 0);
        });
        Case(check, "Native build load: a restored native work keeps its progress and gets the correct owner wallet", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            NativeStructure restored = f.Restored("saved-tower", 12f, 30f, 0.43f);
            f.Load(paper, restored);
            NetCoop.TickJobs(100f, null);
            NetBuild.Site site = f.OnlySite();
            return NetCoop.Jobs.Count == 1 && NetCoop.Jobs[0].Handle > 0
                && site != null && object.ReferenceEquals(site.Structure, restored)
                && object.ReferenceEquals(site.Work, restored.BuildWork)
                && Math.Abs(restored.BuildWork.Progress - 0.43f) < 0.001f
                && object.ReferenceEquals(restored.Purse, f.Rooms)
                && object.ReferenceEquals(restored.BuildWork.Purse, f.Rooms)
                && object.ReferenceEquals(restored.StateMachine.State.Purse, f.Rooms)
                && restored.StateMachine.ChangeCalls == 0;
        });
        Case(check, "Native build completion: only its restored native structure can finish the saved job", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            NativeStructure restored = f.Restored("saved-tower", 12f, 30f, 0.43f);
            f.Load(paper, restored);
            NetCoop.TickJobs(100f, null);
            bool resumed = NetBuild.SiteCount == 1 && NetCoop.Jobs.Count == 1;
            restored.Done = restored.BuildWork.Done = true;
            List<int> finished = NetBuild.Tick(1f);
            NetCoop.CompleteNative(finished);
            return resumed && finished.Count == 1 && NetCoop.Jobs.Count == 0
                && NetBuild.SiteCount == 0;
        });
        Case(check, "Native build handles: a new finished site cannot erase an older unbound saved job", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            NativeStructure restored = f.Restored("saved-tower", 12f, 30f, 0.43f);
            f.Load(paper, restored);
            NativeStructure fresh = f.Start("fresh-tower", 42f, 50f);
            fresh.Done = fresh.BuildWork.Done = true;
            NetCoop.CompleteNative(NetBuild.Tick(1f));
            return NetCoop.Jobs.Count == 1 && NetCoop.Jobs[0].X == 12f
                && NetCoop.Jobs[0].Handle == 0;
        });
        Case(check, "Native build legacy load: only one matching blueprint kind and position may resume", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            ((JObject)paper["Seats"]["p1"]["Jobs"][0]).Remove("StructureKey");
            NativeStructure restored = f.Restored("saved-tower", 12f, 30f, 0.43f);
            f.Load(paper.ToString(), restored);
            NetCoop.TickJobs(100f, null);
            NetBuild.Site site = f.OnlySite();
            return site != null && object.ReferenceEquals(site.Structure, restored)
                && NetCoop.Jobs[0].Handle > 0;
        });
        Case(check, "Native build legacy ambiguity: two colocated matching structures cannot be guessed", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            ((JObject)paper["Seats"]["p1"]["Jobs"][0]).Remove("StructureKey");
            f.Load(paper.ToString(), f.Restored("saved-tower", 12f, 30f, 0.4f),
                f.Restored("another-tower", 12f, 30f, 0.2f));
            NetCoop.TickJobs(100f, null);
            return NetCoop.Jobs.Count == 1 && NetCoop.Jobs[0].Handle == 0
                && NetBuild.SiteCount == 0;
        });
        Case(check, "Native build owner boundary: a restored structure owned by another seat cannot be attached", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            paper["Structures"]["saved-tower"] = "p2";
            f.Load(paper.ToString(), f.Restored("saved-tower", 12f, 30f, 0.4f));
            NetCoop.TickJobs(100f, null);
            return NetCoop.Jobs.Count == 1 && NetCoop.Jobs[0].Handle == 0
                && NetBuild.SiteCount == 0 && NetCoop.StructureOwner("saved-tower") == "p2";
        });
        Case(check, "Native build loading boundary: an incomplete world retains its saved job until native loading finishes", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            f.Load(paper);
            Ifz.SaveHandler.LoadingData = true;
            int scans = UnityEngine.Object.FindObjectsOfTypeCalls;
            NetCoop.TickJobs(100f, null);
            bool held = NetCoop.Jobs.Count == 1 && NetCoop.Jobs[0].Handle == 0
                && NetBuild.SiteCount == 0 && UnityEngine.Object.FindObjectsOfTypeCalls == scans;
            NativeStructure restored = f.Restored("saved-tower", 12f, 30f, 0.4f);
            f.World(restored);
            Ifz.SaveHandler.LoadingData = false;
            NetCoop.TickJobs(100f, null);
            return held && NetBuild.SiteCount == 1 && NetCoop.Jobs[0].Handle > 0;
        });
        Case(check, "Native build stable identity: an unrelated replacement at the same coordinates is never adopted", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            NativeStructure replacement = f.Restored("replacement-tower", 12f, 30f, 0.4f);
            f.Load(paper, replacement);
            NetCoop.TickJobs(100f, null);
            return NetCoop.Jobs.Count == 0 && NetBuild.SiteCount == 0
                && NetCoop.StructureOwner("replacement-tower") == null
                && NetCoop.StructureOwner("saved-tower") == null;
        });
        Case(check, "Native saved destruction: a ruined saved site loses its stale claim while completed buildings retain ownership", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            string paper = NetCoop.CaptureSaveSnapshot();
            NativeStructure ruined = f.Restored("saved-tower", 12f, 30f, 0.4f);
            ruined.Demolished = true;
            f.Load(paper, ruined);
            NetCoop.TickJobs(100f, null);
            bool retired = NetCoop.Jobs.Count == 0 && NetCoop.StructureOwner("saved-tower") == null;
            NativeStructure completed = f.Restored("saved-tower", 12f, 30f, 1f);
            completed.Done = completed.BuildWork.Done = true;
            f.Load(paper, completed);
            NetCoop.TickJobs(100f, null);
            return retired && NetCoop.Jobs.Count == 0 && NetCoop.StructureOwner("saved-tower") == "p1";
        });
        Case(check, "Native build restore index: unresolved jobs share one world scan and Reset discards the old scene", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            paper["Structures"]["saved-tower"] = "p2";
            f.Load(paper.ToString(), f.Restored("saved-tower", 12f, 30f, 0.4f));
            int scans = UnityEngine.Object.FindObjectsOfTypeCalls;
            for (int i = 0; i < 20; i++) NetCoop.TickJobs(100f, null);
            bool oneScan = UnityEngine.Object.FindObjectsOfTypeCalls == scans + 1;
            paper["Structures"]["saved-tower"] = "p1";
            NativeStructure nextScene = f.Restored("saved-tower", 12f, 30f, 0.7f);
            f.Load(paper.ToString(), nextScene);
            NetCoop.TickJobs(100f, null);
            NetBuild.Site site = f.OnlySite();
            return oneScan && site != null && object.ReferenceEquals(site.Structure, nextScene)
                && Math.Abs(site.LastProgress - 0.7f) < 0.001f;
        });
        Case(check, "Native build world reset: changing saves drops native sites and their key mappings", delegate(Fixture f)
        {
            f.Start("saved-tower", 12f, 30f);
            NetBuild.MapKey("saved-tower", 1);
            NetCoop.ResetSaveState();
            return NetBuild.SiteCount == 0 && NetBuild.KeyedHandle("saved-tower") == 0
                && !NetCoop.HasPendingJobs;
        });
        Case(check, "Legacy paid job that can never be built is abandoned after one failed attempt", delegate(Fixture f)
        {
            f.Start("seed-tower", 12f, 30f);                     // materialise the p1 seat in the snapshot
            JObject paper = JObject.Parse(NetCoop.CaptureSaveSnapshot());
            paper["Seats"]["p1"]["Jobs"] = JArray.FromObject(new[]
            {
                new { DraftId = "", Kind = "farmland", X = 12f, Z = 30f, Rotation = 0f, ScaleX = 1f,
                      HoursTotal = 0f, HoursDone = 0f, Native = false, Paid = true, StructureKey = "" }
            });
            f.Load(paper.ToString());
            int attempts = 0;
            CoopEnv env = new CoopEnv
            {
                CreateBuilding = delegate(string draftId, string kind, float x, float z, float rotation, float scaleX)
                { attempts++; return "world refuses this job"; }
            };
            for (int i = 0; i < 6; i++) NetCoop.TickJobs(100f + i * 3600f, env);
            object job = NetCoop.Jobs.Count == 1 ? NetCoop.Jobs[0] : null;
            FieldInfo abandoned = job == null ? null : job.GetType().GetField("Abandoned",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return attempts == 1 && abandoned != null && object.Equals(abandoned.GetValue(job), true);
        });
    }

    internal static void TextureRefreshBatch(Action<string, bool, string> check)
    {
        var resolved=(Dictionary<string,Type>)typeof(ReflectionUtil).GetField("Resolved",Static).GetValue(null);
        var original=new Dictionary<string,Type>(resolved,StringComparer.Ordinal);
        FieldInfo assemblyCount=typeof(ReflectionUtil).GetField("_assemblyCount",Static);
        object oldAssemblyCount=assemblyCount.GetValue(null);
        MethodInfo install=typeof(NetBuild).GetMethod("InstallBuildingTextureHook",Static);
        MethodInfo remove=typeof(NetBuild).GetMethod("RemoveBuildingTextureHook",Static);
        MethodInfo begin=typeof(NetBuild).GetMethod("BeginReplicaBatch",Static);
        MethodInfo end=typeof(NetBuild).GetMethod("EndReplicaBatch",Static);
        MethodInfo prefix=typeof(NetBuild).GetMethod("BuildingTextureRefreshPrefix",Static);
        bool passed=false; string detail="native texture refresh batching is not connected to replica materialization";
        var manager=new TextureManager();
        try
        {
            if(install==null||remove==null||begin==null||end==null||prefix==null)
            { check("Native build performance: network replica changes batch the official map-texture rebuild",false,detail); return; }
            resolved["MapEssentials.OrthographicMapTexturesManager"]=typeof(TextureManager);
            assemblyCount.SetValue(null,AppDomain.CurrentDomain.GetAssemblies().Length);
            install.Invoke(null,null);
            begin.Invoke(null,null); begin.Invoke(null,null);
            bool first=(bool)prefix.Invoke(null,new object[]{manager});
            bool second=(bool)prefix.Invoke(null,new object[]{manager});
            end.Invoke(null,null);
            bool deferred=manager.Refreshes==0;
            end.Invoke(null,null);
            bool coalesced=manager.Refreshes==1;
            bool nativePath=(bool)prefix.Invoke(null,new object[]{manager});
            if(nativePath) manager.RequestBuildingsTexture();
            passed=!first&&!second&&deferred&&coalesced&&nativePath&&manager.Refreshes==2;
            detail="suppressed="+(!first&&!second)+" nestedDeferred="+deferred+" batchRefreshes="+(manager.Refreshes-1)+" singleNativeRefresh="+nativePath;
        }
        catch(Exception error){detail=error.GetBaseException().Message;}
        finally
        {
            try{remove?.Invoke(null,null);}catch(Exception){}
            resolved.Clear();foreach(var pair in original)resolved[pair.Key]=pair.Value;
            assemblyCount.SetValue(null,oldAssemblyCount);
        }
        check("Native build performance: network replica changes batch the official map-texture rebuild",passed,detail);
    }

    private static void InvokeWallPost(Gameplay.Rebuilding.Walls.Wall wall)
    {
        MethodInfo postfix = typeof(NetNative).GetMethod("WallPost", Static);
        if (postfix.GetParameters().Length == 1) postfix.Invoke(null, new object[] { wall });
        else postfix.Invoke(null, new object[] { wall, new object[] { null, null, null, wall.IsGenerated } });
    }

    private static bool Near(float value, float expected) { return Math.Abs(value - expected) < 0.001f; }
    private static string CompletePaidLegacy(string draft, string kind, float x, float z, float yaw, float scale)
    {
        MethodInfo method = typeof(NetBuild).GetMethod("CompletePaidLegacy");
        return method == null ? "legacy completion API unavailable"
            : method.Invoke(null, new object[] { draft, kind, x, z, yaw, scale }) as string;
    }
    private static bool BindRequest(ushort request, int handle)
    {
        MethodInfo method = typeof(NetPredict).GetMethod("BindRequest");
        return method != null && object.Equals(method.Invoke(null, new object[] { request, handle }), true);
    }
    private static bool Ack(ushort request, bool ok, string key)
    {
        MethodInfo method = typeof(NetPredict).GetMethod("OnResult");
        if (method == null) return false;
        method.Invoke(null, new object[] { request, ok, key });
        return true;
    }
    private static float Field(object value, string name)
    {
        FieldInfo field = value.GetType().GetField(name);
        return field == null ? float.NaN : Convert.ToSingle(field.GetValue(value));
    }

    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> test)
    {
        bool passed = false;
        string detail = "";
        try { using (Fixture fixture = new Fixture()) passed = test(fixture); }
        catch (Exception e) { detail = e.GetBaseException().Message; }
        check(name, passed, detail);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private readonly UnityEngine.Object[] _oldWorld;
        private readonly bool _hadWorld;
        private readonly bool _oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        private readonly bool _oldLoading = Ifz.SaveHandler.LoadingData;
        private readonly Func<bool> _oldRoute = NetNative.ShouldRoute;
        private readonly Action<string, string, float, float> _oldOrder = NetNative.OrderBuild;
        private readonly Func<object, string, string, float, float, int> _oldRegister = NetNative.RegisterLocal;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "ifz-native-sites-" + Guid.NewGuid().ToString("N"));
        public NativeRooms Rooms;
        private readonly Gameplay.Rebuilding.Towers.TowerFactory _factory = new Gameplay.Rebuilding.Towers.TowerFactory();
        public readonly Gameplay.Rebuilding.Walls.WallFactory WallFactory = new Gameplay.Rebuilding.Walls.WallFactory();
        public readonly Gameplay.Rebuilding.Towers.TowersController Towers;

        public Fixture()
        {
            Towers = new Gameplay.Rebuilding.Towers.TowersController(_factory);
            _hadWorld = UnityEngine.Object.Registry.TryGetValue(typeof(NativeStructure), out _oldWorld);
            NetCoop.Reset();
            NetPredict.Reset();
            NetCoop.Arm();
            NetCoop.Enter("p1");
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            Ifz.SaveHandler.LoadingData = false;
            NetNative.ShouldRoute = null;
            NetNative.RegisterLocal = null;
            Set(typeof(NetBuild), "_bound", true);
            Set(typeof(NetBuild), "_datasInstance", typeof(Catalogue).GetProperty("Instance"));
            Set(typeof(NetBuild), "_draftById", typeof(Catalogue).GetMethod("GetPlaceableObjectDraftById"));
            Set(typeof(NetBuild), "_structureType", typeof(NativeStructure));
            Set(typeof(NetBuild), "_stateMachine", typeof(NativeStructure).GetField("StateMachine"));
            Set(typeof(NetBuild), "_buildWork", typeof(NativeStructure).GetProperty("BuildWork"));
            Set(typeof(NetBuild), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetBuild), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            Set(typeof(NetBuild), "_changeTo", typeof(NativeMachine).GetMethod("ChangeTo"));
            Set(typeof(NetBuild), "_progress", typeof(NativeWork).GetProperty("Progress"));
            Set(typeof(NetBuild), "_setProgress", typeof(NativeWork).GetMethod("SetProgress"));
            Set(typeof(NetBuild), "_isDone", typeof(NativeWork).GetProperty("IsDone"));
            Set(typeof(NetBuild), "_maxWorkers", typeof(NativeWork).GetProperty("MaxWorkers"));
            Set(typeof(NetBuild), "_removeAllWorkers", typeof(NativeWork).GetMethod("RemoveAllWorkers"));
            Set(typeof(NetBuild), "_buildNow", typeof(NativeStructure).GetMethod("BuildImmediately"));
            Set(typeof(NetBuild), "_constructingState", typeof(NativeState));
            Set(typeof(NetNative), "_structureDraft", typeof(NativeStructure).GetProperty("Draft"));
            Set(typeof(NetNative), "_draftId", typeof(NativeDraft).GetProperty("Id"));
            Set(typeof(NetNative), "_draftKind", typeof(NativeDraft).GetProperty("PlaceableObjectType"));
            Set(typeof(NetNative), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetNative), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            FieldInfo geometryCallback = typeof(NetNative).GetField("OrderBuildGeometry");
            if (geometryCallback != null) Set(typeof(NetNative), geometryCallback.Name, null);
            FieldInfo requestCallback = typeof(NetNative).GetField("OrderBuildRequest");
            if (requestCallback != null) Set(typeof(NetNative), requestCallback.Name, null);
            Set(typeof(NetSync), "_getId", typeof(NativeStructure).GetMethod("GetId"));
            Set(typeof(NetSync), "_draft", typeof(NativeStructure).GetProperty("Draft"));
            Set(typeof(NetSync), "_draftId", typeof(NativeDraft).GetProperty("Id"));
            Set(typeof(NetSync), "_isDone", typeof(NativeStructure).GetProperty("IsDone"));
            Set(typeof(NetSync), "_buildWork", typeof(NativeStructure).GetProperty("BuildWork"));
            Set(typeof(NetSync), "_workProgress", typeof(NativeWork).GetProperty("Progress"));
            Set(typeof(NetSync), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetSync), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            FieldInfo wallHook = typeof(NetNative).GetField("_wallBuild", Static)
                ?? typeof(NetNative).GetField("_wallCreate", Static);
            if (wallHook != null) Set(typeof(NetNative), wallHook.Name, null);
            Set(typeof(NetTreasury), "_typesResolved", false);
            Set(typeof(NetTreasury), "_resourceIdType", null);
            Set(typeof(NetTreasury), "_tryAddStockroom", typeof(NativeRooms).GetMethod("TryAddStockroom"));
            Set(typeof(NetTreasury), "_stockrooms", typeof(NativeRooms).GetField("_stockrooms",
                BindingFlags.NonPublic | BindingFlags.Instance));
            CacheFactory();
            Wallet();
            World();
        }

        private void Set(Type type, string name, object value)
        {
            FieldInfo field = type.GetField(name, Static | BindingFlags.Public);
            if (!_saved.ContainsKey(field)) _saved[field] = field.GetValue(null);
            field.SetValue(null, value);
        }

        private void CacheFactory()
        {
            IDictionary values = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
            IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
            values[typeof(Gameplay.Rebuilding.Towers.TowerFactory)] = _factory;
            times[typeof(Gameplay.Rebuilding.Towers.TowerFactory)] = UnityEngine.Time.unscaledTime;
            values[typeof(Gameplay.Rebuilding.Towers.TowersController)] = Towers;
            times[typeof(Gameplay.Rebuilding.Towers.TowersController)] = UnityEngine.Time.unscaledTime;
            values[typeof(Gameplay.Rebuilding.Walls.WallFactory)] = WallFactory;
            times[typeof(Gameplay.Rebuilding.Walls.WallFactory)] = UnityEngine.Time.unscaledTime;
        }

        private void Wallet()
        {
            NetCoop.Enter("p1");
            NetTreasury.Get("res_wood");
            IDictionary purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null);
            object seat = purses["p1"];
            Rooms = new NativeRooms();
            Type type = seat.GetType();
            type.GetField("Native").SetValue(seat, true);
            type.GetField("Controller").SetValue(seat, Rooms);
            type.GetField("Container").SetValue(seat, Rooms.Container);
            Set(typeof(NetTreasury), "_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            Set(typeof(NetTreasury), "_getQuantity", Rooms.Container.GetType().GetMethod("GetResourceQuantity"));
        }

        public NativeStructure Start(string id, float x, float z)
        {
            CacheFactory();
            NativeStructure made = Restored(id, x, z, 0f);
            made.Draft = null;
            string error = StartRaw(made, x, z);
            if (error != null || NetCoop.Jobs.Count == 0 || !NetCoop.Jobs[NetCoop.Jobs.Count - 1].Native)
                throw new InvalidOperationException("native StartBuild did not reach the real site path: " + error);
            return made;
        }

        public string StartRaw(NativeStructure made, float x, float z)
        {
            CacheFactory();
            _factory.Next = made;
            return NetCoop.StartBuild("bld_tower", NetKinds.Tower, x, z, 5f, 0f, 6f);
        }

        public void PrepareCommand(NativeStructure made) { CacheFactory(); _factory.Next = made; }

        public int Replica(NativeStructure made, float x, float z)
        {
            CacheFactory();
            _factory.Next = made;
            return NetBuild.SpawnReplica("bld_tower", x, z);
        }

        public string StartGeometry(NativeStructure made, string kind, float rotation, float scaleX)
        {
            MethodInfo method = typeof(NetCoop).GetMethod("StartBuild");
            if (method.GetParameters().Length != 9) return "geometry API unavailable";
            CacheFactory();
            _factory.Next = made;
            WallFactory.Next = made as Gameplay.Rebuilding.Walls.Wall;
            string draft = kind == NetKinds.Wall ? "bld_wall" : "bld_tower";
            return method.Invoke(null, new object[] { draft, kind, made.transform.position.x, made.transform.position.z,
                5f, 0f, 6f, rotation, scaleX }) as string;
        }

        public int ReplicaGeometry(NativeStructure made, float rotation, float scaleX)
        {
            MethodInfo method = typeof(NetBuild).GetMethod("SpawnReplica");
            if (method.GetParameters().Length != 5) return 0;
            CacheFactory();
            _factory.Next = made;
            return (int)method.Invoke(null, new object[] { "bld_tower", 12f, 30f, rotation, scaleX });
        }

        public WorldBuilding Describe(NativeStructure native)
        { return typeof(NetSync).GetMethod("Describe", Static).Invoke(null, new object[] { native }) as WorldBuilding; }

        public NativeStructure Restored(string id, float x, float z, float progress)
        {
            NativeStructure structure = new NativeStructure { Id = id };
            structure.transform.position = new UnityEngine.Vector3(x, 0f, z);
            structure.BuildWork.SetProgress(progress, true);
            return structure;
        }

        public void World(params NativeStructure[] structures)
        { UnityEngine.Object.Registry[typeof(NativeStructure)] = structures; }

        public void Load(string paper, params NativeStructure[] structures)
        {
            NetCoop.WriteSaveSnapshot(_directory, paper);
            NetBuild.Reset();
            World(structures);
            NetCoop.Load(_directory);
            NetCoop.Arm();
            Wallet();
        }

        public NetBuild.Site OnlySite()
        {
            IList sites = (IList)typeof(NetBuild).GetField("Sites", Static).GetValue(null);
            return sites.Count == 1 ? (NetBuild.Site)sites[0] : null;
        }

        public void Dispose()
        {
            NetCoop.Reset();
            NetPredict.Reset();
            foreach (KeyValuePair<FieldInfo, object> pair in _saved) pair.Key.SetValue(null, pair.Value);
            if (_hadWorld) UnityEngine.Object.Registry[typeof(NativeStructure)] = _oldWorld;
            else UnityEngine.Object.Registry.Remove(typeof(NativeStructure));
            ((IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null)).Remove(typeof(Gameplay.Rebuilding.Towers.TowerFactory));
            ((IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null)).Remove(typeof(Gameplay.Rebuilding.Towers.TowerFactory));
            ((IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null)).Remove(typeof(Gameplay.Rebuilding.Towers.TowersController));
            ((IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null)).Remove(typeof(Gameplay.Rebuilding.Towers.TowersController));
            ((IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null)).Remove(typeof(Gameplay.Rebuilding.Walls.WallFactory));
            ((IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null)).Remove(typeof(Gameplay.Rebuilding.Walls.WallFactory));
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = _oldStarted;
            Ifz.SaveHandler.LoadingData = _oldLoading;
            NetNative.ShouldRoute = _oldRoute;
            NetNative.OrderBuild = _oldOrder;
            NetNative.RegisterLocal = _oldRegister;
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }

    public sealed class Catalogue
    {
        public static Catalogue Instance { get; } = new Catalogue();
        public NativeDraft GetPlaceableObjectDraftById(string id)
        {
            return new NativeDraft { Id = id, Kind = id == "bld_wall" ? "Wall" : "Tower",
                HasStorageModule = id == "bld_storage_tower", IsStockroom = id == "bld_storage_tower" };
        }
    }
    public sealed class NativeDraft
    {
        public string Id { get; set; } = "bld_tower";
        public string Kind { get; set; } = "Tower";
        public string PlaceableObjectType { get { return Kind; } }
        public object Prefab { get; } = new object();
        public bool HasStorageModule, IsStockroom, IsPrivateStockroom;
    }
    public sealed class NativeRooms : Controllers.StockroomsController
    {
        private readonly HashSet<NativeStructure> _stockrooms = new HashSet<NativeStructure>();
        public bool FailAdopt, FailAfterAdopt;
        public int Capacity, Recalculations;
        public int MemberCount { get { return _stockrooms.Count; } }
        public void TryAddStockroom(object structure)
        {
            if (FailAdopt) throw new InvalidOperationException("native storage adoption failed");
            NativeStructure made = structure as NativeStructure;
            if (made == null || !made.Draft.HasStorageModule || !made.Draft.IsStockroom
                || made.Draft.IsPrivateStockroom || !_stockrooms.Add(made)) return;
            made.StructureResourceContainer.OnCapacityUpdated += OnStockroomCapacityUpdate;
            UpdateCapacity();
            if (FailAfterAdopt) throw new InvalidOperationException("native storage adoption failed after membership");
        }
        private void OnStockroomCapacityUpdate(NativeStore store, int capacity) { UpdateCapacity(); }
        private int UpdateCapacity()
        {
            Recalculations++;
            Capacity = 0;
            foreach (NativeStructure room in _stockrooms) Capacity += room.StructureResourceContainer.Capacity;
            return 0;
        }
    }
    public sealed class NativeStore
    {
        public int Capacity = 10;
        public event Action<NativeStore, int> OnCapacityUpdated;
        public int ListenerCount
        { get { return OnCapacityUpdated == null ? 0 : OnCapacityUpdated.GetInvocationList().Length; } }
    }
    public sealed class NativeState
    { public NativeRooms Purse; public NativeStateType StateType = NativeStateType.Constructing; }
    public enum NativeStateType { Constructing, Complete, Empty }
    public sealed class NativeMachine
    {
        private readonly Dictionary<NativeStateType, NativeState> _structureStates =
            new Dictionary<NativeStateType, NativeState> { { NativeStateType.Constructing, new NativeState() } };
        public NativeState State { get { return _structureStates[NativeStateType.Constructing]; } }
        public NativeState CurrentState { get { return State; } }
        public int ChangeCalls;
        public void ChangeTo(NativeStateType type, bool silently) { ChangeCalls++; }
    }
    public sealed class NativeWork
    {
        public NativeRooms Purse;
        public bool Done;
        public bool FailRead;
        public int Cost = 5;
        public float Progress { get; private set; }
        public bool IsDone { get { if (FailRead) throw new InvalidOperationException("temporary native work failure"); return Done; } }
        public int MaxWorkers { get; set; } = 3;
        public void RemoveAllWorkers() { }
        public void SetProgress(float value, bool silently) { Progress = value; }
    }
    public class NativeStructure : UnityEngine.MonoBehaviour
    {
        public string Id { get; set; }
        public NativeRooms Purse;
        public NativeStore StructureResourceContainer { get; } = new NativeStore();
        public NativeMachine StateMachine = new NativeMachine();
        private readonly NativeWork _work = new NativeWork();
        public NativeWork BuildWork { get { return FastBuild && Done ? null : _work; } }
        public NativeWork ProductionWork;
        public NativeDraft Draft { get; set; } = new NativeDraft();
        public bool Done;
        public bool Demolished;
        public bool Rubble;
        public bool FailDraft, FailPlacement;
        public bool FailBuildImmediately;
        public bool FastBuild;
        public int SetDraftCalls, Placements, BuildImmediatelyCalls;
        public float PlacementRotation, PlacementScaleX;
        public event Action<NativeStructure> OnPlaced;
        public bool IsDone { get { return Done; } }
        public bool IsDemolishedOrRubble { get { return Demolished || Rubble; } }
        public bool IsClaimedByPlayer { get { return true; } }
        public string GetId() { return string.IsNullOrEmpty(Id) ? "instance-ephemeral" : Id; }
        public void SetId(string id) { Id = id; }
        public float VisibleProgress;
        protected void SetConstructionProgress(float progress) { VisibleProgress = progress; }
        public void BuildImmediately()
        {
            BuildImmediatelyCalls++;
            if (FailBuildImmediately) throw new InvalidOperationException("native immediate completion failed");
            _work.Cost = 0;
            _work.SetProgress(1f, true);
            _work.Done = Done = true;
        }
        public void SetDraft(NativeDraft draft)
        {
            SetDraftCalls++;
            if (FailDraft) throw new InvalidOperationException("native SetDraft failed");
            Draft = draft;
        }
        public object OnCursorReleased(bool place)
        {
            if (FailPlacement) throw new InvalidOperationException("native placement failed");
            Placements++;
            RecordPlacement();
            if (place && OnPlaced != null) OnPlaced(this);
            if (FastBuild) Done = true;
            NetNative.OnPlaced(this, place);
            return null;
        }
        public void RecordPlacement()
        {
            PlacementRotation = transform.rotation.eulerAngles.y;
            PlacementScaleX = transform.localScale.x;
        }
    }
}

namespace Gameplay.Rebuilding.Walls
{
    public sealed class Wall : NativeBuildPersistenceRegressionTests.NativeStructure
    {
        public bool IsGenerated { get; set; }
        public void StartBuilding(NativeBuildPersistenceRegressionTests.NativeDraft draft, Action<Wall> built = null)
        {
            SetDraft(draft);
            Placements++;
            RecordPlacement();
        }
    }
    public sealed class WallFactory
    {
        public Wall Next;
        public float LastRotation;
        public Wall Create(object prefab, UnityEngine.Vector3 position, UnityEngine.Quaternion rotation, bool isGenerated)
        {
            Wall wall = Next ?? new Wall();
            wall.Draft = null; wall.IsGenerated = isGenerated;
            wall.transform.position = position;
            wall.transform.rotation = rotation; LastRotation = rotation.eulerAngles.y;
            return wall;
        }
    }
}

namespace Gameplay.Rebuilding.Towers
{
    public sealed class TowerFactory
    {
        public NativeBuildPersistenceRegressionTests.NativeStructure Next;
        public NativeBuildPersistenceRegressionTests.NativeStructure Create(object prefab) { return Next; }
    }
    public sealed class TowersController
    {
        private readonly TowerFactory _factory;
        public readonly List<NativeBuildPersistenceRegressionTests.NativeStructure> Towers =
            new List<NativeBuildPersistenceRegressionTests.NativeStructure>();
        public TowersController(TowerFactory factory) { _factory = factory; }
        private NativeBuildPersistenceRegressionTests.NativeStructure CreateTower(
            NativeBuildPersistenceRegressionTests.NativeDraft draft)
        {
            NativeBuildPersistenceRegressionTests.NativeStructure tower = _factory.Create(draft.Prefab);
            tower.SetDraft(draft);
            tower.OnPlaced += OnTowerPlaced;
            return tower;
        }
        private void OnTowerPlaced(NativeBuildPersistenceRegressionTests.NativeStructure tower)
        {
            Towers.Add(tower);
            tower.StateMachine.ChangeTo(NativeBuildPersistenceRegressionTests.NativeStateType.Constructing, true);
            tower.OnPlaced -= OnTowerPlaced;
        }
    }
}
