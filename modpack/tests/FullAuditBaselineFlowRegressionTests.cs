using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;

internal static class FullAuditBaselineFlowRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed class Progress { public int Built; public bool Disposed; }
    private sealed class Link : INetLink, INetBackpressureLink
    {
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Allow = true, BlockReady;
        public bool Connected { get; private set; } = true;
        public bool HasPendingMessages { get { return false; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped;
        public bool TrySend(NetMessage message)
        { if (!Connected || !Allow || BlockReady && message.Type == NetMsg.BaselineReady) return false; Sent.Add(message); return true; }
        public void Send(NetMessage message) { if (Connected) Sent.Add(message); }
        public bool TryReceive(out NetMessage message) { message = null; return false; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { Connected = false; }
        public void Drop() { Connected = false; if (OnDropped != null) OnDropped("fixture closed"); }
    }
    private static IEnumerable<NetMessage> Frames(Progress progress, int count, int bytes = 4)
    {
        try
        {
            for (int i = 0; i < count; i++)
            {
                progress.Built++; byte[] payload = new byte[bytes]; payload[0] = (byte)i;
                yield return new NetMessage(NetMsg.Units, payload); yield return null;
            }
        }
        finally { progress.Disposed = true; }
    }
    private static NetSession Host(INetLink link)
    {
        var session = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true };
        session.HostOn(link, 0);
        // This fixture starts at the already-authenticated pump boundary. Identity
        // admission is exercised separately; BeginBaseline still checks Active.
        typeof(NetSession).GetField("_phase", Hidden).SetValue(session, NetPhase.Active); return session;
    }
    private static void Ready(NetSession session)
    { typeof(NetSession).GetMethod("Dispatch", Hidden).Invoke(session, new object[] { new NetMessage(NetMsg.WorldReady, new byte[0]) }); }
    public static void Run(Action<string, bool, string> check)
    {
        Admission(check); BackpressureAndCancellation(check); Ordering(check); Fairness(check); TcpRecovery(check); TcpLargeFrameControl(check); TcpReceiveBackpressure(check); SteamFlow(check); SourceFailure(check);
        NativeBuildingPacing(check); NativeCombatPacing(check); NativeCityPacing(check); NativeGroupPacing(check); NativeStructureOwnershipPacing(check);
    }
    private sealed class NativeGroup : Gameplay.Units.Group
    { public List<NativePerson> Characters { get; } = new List<NativePerson>(); }
    internal static void NativeGroupPacing(Action<string, bool, string> check, Action duringSnapshot = null)
    {
        var saved = Save(typeof(NetGroups)); UnityEngine.Object[] oldScenes;
        bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            var squad = new NativeGroup { Id = "paced-group", Type = "inf_human" };
            for (int i = 0; i < 2001; i++) squad.Characters.Add(new NativePerson { Key = "group-person-" + i });
            var controller = new Gameplay.Units.SquadsController(); controller.StubSquads.Add(squad);
            var scene = new Zenject.SceneContext(); scene.Container.Values[controller.GetType()] = controller;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene }; GameBridge.ClearResolveCache();
            Set(typeof(NetGroups), "_bound", true); Set(typeof(NetGroups), "_groups", null);
            Set(typeof(NetGroups), "_id", typeof(NativeGroup).GetProperty("Id")); Set(typeof(NetGroups), "_type", typeof(NativeGroup).GetProperty("Type"));
            Set(typeof(NetGroups), "_characters", typeof(NativeGroup).GetProperty("Characters"));
            Set(typeof(NetGroups), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetGroups), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            MethodInfo factory = typeof(NetGroups).GetMethod("BaselineStream", BindingFlags.Static | BindingFlags.Public);
            if (factory == null)
            { check("Native group pacing: a large native group yields between identity slices and preserves every member", false, "no incremental group producer"); return; }
            NativePerson.Reads = 0; int last = 0, largest = 0; var groups = new List<GroupState>();
            using (var iterator = ((IEnumerable<NetMessage>)factory.Invoke(null, null)).GetEnumerator())
            {
                while (iterator.MoveNext())
                {
                    largest = Math.Max(largest, NativePerson.Reads-last); last = NativePerson.Reads;
                    if (iterator.Current != null) groups.AddRange(NetCmd.DecGroups(iterator.Current.Payload));
                    if (NativePerson.Reads == 128)
                    {
                        squad.Characters.RemoveAt(0);
                        duringSnapshot?.Invoke();
                    }
                }
            }
            check(duringSnapshot == null ? "Native group pacing: a large native group yields between identity slices and preserves every member"
                    : "Native group pacing: another guest joining mid-snapshot preserves all identities",
                largest <= 128 && groups.Count == 1 && groups[0].Members == 2001 && groups[0].CharacterIds.Length == 2001
                    && groups[0].CharacterIds[0] == "group-person-0" && groups[0].CharacterIds[2000] == "group-person-2000",
                "largest=" + largest + " groups=" + groups.Count + " identities=" + (groups.Count == 0 ? 0 : groups[0].CharacterIds.Length));
        }
        finally
        {
            NetGroups.Reset(); Restore(saved); if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext)); GameBridge.ClearResolveCache();
        }
    }
    private sealed class NativeCity
    {
        public static int Reads;
        public bool IsClaimedByPlayer { get { Reads++; return false; } }
        public bool IsDone { get { return true; } }
        public NativeDraft Draft { get; } = new NativeDraft();
        public string GetId() { return "unused-city"; }
    }
    private static void NativeCityPacing(Action<string, bool, string> check)
    {
        var saved = Save(typeof(NetAdopt)); UnityEngine.Object[] oldScenes;
        bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            var buildings = new List<NativeCity>(); for (int i = 0; i < 4097; i++) buildings.Add(new NativeCity());
            var controller = new Controllers.BuildingsController { Buildings = buildings };
            var scene = new Zenject.SceneContext(); scene.Container.Values[controller.GetType()] = controller;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene }; GameBridge.ClearResolveCache();
            Set(typeof(NetAdopt), "_bound", true); Set(typeof(NetAdopt), "_buildings", typeof(Controllers.BuildingsController).GetProperty("Buildings"));
            Set(typeof(NetAdopt), "_isClaimed", typeof(NativeCity).GetProperty("IsClaimedByPlayer"));
            Set(typeof(NetAdopt), "_isDone", typeof(NativeCity).GetProperty("IsDone").GetGetMethod());
            Set(typeof(NetAdopt), "_draft", typeof(NativeCity).GetProperty("Draft")); Set(typeof(NetAdopt), "_getId", typeof(NativeCity).GetMethod("GetId"));
            NativeCity.Reads = 0;
            var source = (IEnumerable<NetMessage>)typeof(NetPatches).GetMethod("BuildingBaselineStream", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { null });
            bool yielded; using (IEnumerator<NetMessage> iterator = source.GetEnumerator()) yielded = iterator.MoveNext() && iterator.Current == null;
            check("Native city pacing: unsupported city buildings yield within 128 native ownership reads",
                yielded && NativeCity.Reads <= 128, "yielded=" + yielded + " reads=" + NativeCity.Reads);
            NativeCity.Reads = 0;
            source = (IEnumerable<NetMessage>)typeof(NetPatches).GetMethod("InitialStateStream", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { null });
            using (IEnumerator<NetMessage> iterator = source.GetEnumerator()) yielded = iterator.MoveNext() && iterator.Current == null;
            check("Native city pacing: the real joining producer does not eagerly describe every city building before its first yield",
                yielded && NativeCity.Reads <= 128, "yielded=" + yielded + " reads=" + NativeCity.Reads);
        }
        finally
        {
            Restore(saved); if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext)); GameBridge.ClearResolveCache();
        }
    }
    private sealed class NativeDraft { public string Id { get; set; } = "bld_tower"; }
    private sealed class NativeStructure : UnityEngine.Component
    {
        public static int Reads;
        public string Id;
        public NativeDraft Draft { get; set; } = new NativeDraft();
        public bool IsDone { get { return true; } }
        public string GetId() { Reads++; return Id; }
    }
    private sealed class NativeObjects
    { public List<NativeStructure> Objects { get; } = new List<NativeStructure>(); }
    private static void NativeStructureOwnershipPacing(Action<string, bool, string> check)
    {
        var saved = Save(typeof(NetStructureOrders)); var ownership = NetCoop.ExportStructureOwners();
        try
        {
            NetCoop.ImportStructureOwners(new Dictionary<string, string>());
            var buildings = new List<object>();
            for (int i = 0; i < 4097; i++) buildings.Add(new NativeStructure { Id = "unclaimed-building-" + i });
            NetStructureOrders.Snapshot = () => buildings; NativeStructure.Reads = 0;
            bool yielded; using (var iterator = NetStructureOrders.BaselineStream().GetEnumerator())
                yielded = iterator.MoveNext() && iterator.Current == null;
            check("Native structure pacing: ownership filtering yields before scanning a whole unclaimed city",
                yielded && NativeStructure.Reads <= 128, "yielded=" + yielded + " reads=" + NativeStructure.Reads);
        }
        finally { Restore(saved); NetCoop.ImportStructureOwners(ownership); }
    }
    private static Dictionary<FieldInfo, object> Save(Type type)
    {
        var result = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            if (!field.IsInitOnly && !field.IsLiteral) result[field] = field.GetValue(null);
        return result;
    }
    private static void Set(Type type, string field, object value)
    { type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, value); }
    private static void Restore(Dictionary<FieldInfo, object> saved)
    { foreach (var field in saved) field.Key.SetValue(null, field.Value); }
    private static void NativeBuildingPacing(Action<string, bool, string> check)
    {
        var saved = Save(typeof(NetSync)); UnityEngine.Object[] oldScenes;
        bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            var objects = new NativeObjects();
            for (int i = 0; i < 4097; i++) objects.Objects.Add(new NativeStructure { Id = "paced-building-" + i });
            var router = new Gameplay.ObjectOnMap.PlaceableObjectsController { FarmlandsController = objects };
            var scene = new Zenject.SceneContext(); scene.Container.Values[typeof(Gameplay.ObjectOnMap.PlaceableObjectsController)] = router;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache();
            Set(typeof(NetSync), "_bound", true); Set(typeof(NetSync), "_structureType", typeof(NativeStructure));
            Set(typeof(NetSync), "_objects", typeof(NativeObjects).GetProperty("Objects"));
            Set(typeof(NetSync), "_draft", typeof(NativeStructure).GetProperty("Draft"));
            Set(typeof(NetSync), "_draftId", typeof(NativeDraft).GetProperty("Id"));
            Set(typeof(NetSync), "_getId", typeof(NativeStructure).GetMethod("GetId"));
            Set(typeof(NetSync), "_isDone", typeof(NativeStructure).GetProperty("IsDone"));
            Set(typeof(NetSync), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetSync), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            NetSync.MaxOpsPerMessage = 48; NativeStructure.Reads = 0;
            var factory = typeof(NetPatches).GetMethod("BuildingBaselineStream", BindingFlags.Static | BindingFlags.NonPublic);
            var source = (IEnumerable<NetMessage>)factory.Invoke(null, new object[] { new List<BuildingOp>() });
            int largest = 0, last = 0, count = 0, frames = 0; var keys = new HashSet<string>();
            using (IEnumerator<NetMessage> iterator = source.GetEnumerator())
            {
                while (iterator.MoveNext())
                {
                    largest = Math.Max(largest, NativeStructure.Reads - last); last = NativeStructure.Reads; frames++;
                    if (iterator.Current == null) continue;
                    foreach (BuildingOp op in NetCmd.DecBuildings(iterator.Current.Payload)) { count++; keys.Add(op.Key); }
                    if (frames == 1) objects.Objects.RemoveAt(0);
                }
                largest = Math.Max(largest, NativeStructure.Reads - last);
            }
            check("Native building pacing: each generated step reads at most 128 structures and a live source edit does not invalidate the captured baseline",
                largest <= 128 && count == 4097 && keys.Count == 4097 && keys.Contains("paced-building-0") && keys.Contains("paced-building-4096"),
                "largest=" + largest + " count=" + count + " unique=" + keys.Count + " steps=" + frames);
            foreach (NativeStructure item in objects.Objects) item.Draft = null; NativeStructure.Reads = 0;
            source = (IEnumerable<NetMessage>)factory.Invoke(null, new object[] { new List<BuildingOp>() });
            bool yielded; using (IEnumerator<NetMessage> iterator = source.GetEnumerator()) yielded = iterator.MoveNext() && iterator.Current == null;
            check("Native building pacing: a world of unsupported structures yields without scanning every native object",
                yielded && NativeStructure.Reads <= 128, "yielded=" + yielded + " reads=" + NativeStructure.Reads);
        }
        finally
        {
            Restore(saved); if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext)); GameBridge.ClearResolveCache();
        }
    }
    private sealed class NativeHealth { public float Hp { get; set; } = 25f; public float MaxHp { get; set; } = 100f; }
    private sealed class NativePerson
    {
        public static int Reads; public string Key;
        public string Id { get { Reads++; return Key; } }
        public NativeHealth Health { get; set; } = new NativeHealth();
    }
    private static void NativeCombatPacing(Action<string, bool, string> check)
    {
        var combat = Save(typeof(NetCombat)); var units = Save(typeof(NetUnits));
        UnityEngine.Object[] oldScenes;
        bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            NetUnits.Unbind();
            var group = new NativeGroup();
            for (int i = 0; i < 2001; i++) group.Characters.Add(new NativePerson { Key = "paced-person-" + i });
            var controller = new Gameplay.Units.SquadsController(); controller.StubSquads.Add(group);
            var scene = new Zenject.SceneContext(); scene.Container.Values[controller.GetType()] = controller;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene }; GameBridge.ClearResolveCache();
            Set(typeof(NetUnits), "_bound", true);
            Set(typeof(NetUnits), "_citizens", null); Set(typeof(NetUnits), "_workers", null);
            Set(typeof(NetUnits), "_groupType", typeof(NativeGroup));
            Set(typeof(NetUnits), "_groupCharacters", typeof(NativeGroup).GetProperty("Characters"));
            Set(typeof(NetUnits), "_squadsControllerType", controller.GetType());
            Set(typeof(NetUnits), "_squads", controller.GetType().GetProperty("Squads"));
            Set(typeof(NetCombat), "_bound", true); Set(typeof(NetCombat), "_id", typeof(NativePerson).GetProperty("Id"));
            Set(typeof(NetCombat), "_health", typeof(NativePerson).GetProperty("Health"));
            Set(typeof(NetCombat), "_hp", typeof(NativeHealth).GetProperty("Hp"));
            Set(typeof(NetCombat), "_maxHp", typeof(NativeHealth).GetProperty("MaxHp"));
            NetCombat.MaxPerTick = 96; NativePerson.Reads = 0;
            IEnumerable<NetMessage> source = NetCombat.BaselineStream();
            int largest = 0, last = 0, count = 0, packets = 0; bool values = true; var ids = new HashSet<string>();
            using (IEnumerator<NetMessage> iterator = source.GetEnumerator())
            {
                while (iterator.MoveNext())
                {
                    largest = Math.Max(largest, NativePerson.Reads - last); last = NativePerson.Reads;
                    if (iterator.Current == null) continue; packets++;
                    List<CombatState> states = NetCmd.DecCombat(iterator.Current.Payload); values &= states.Count <= 96;
                    foreach (CombatState state in states) { count++; ids.Add(state.Id); values &= Math.Abs(state.Hp01 - 0.25f) < 0.001f && !state.Dead; }
                }
                largest = Math.Max(largest, NativePerson.Reads - last);
            }
            check("Native combat pacing: wound generation yields within 128 native reads and sends every newcomer wound in bounded packets",
                largest <= 128 && count == 2001 && ids.Count == 2001 && values && packets == 21,
                "largest=" + largest + " count=" + count + " unique=" + ids.Count + " packets=" + packets);
            foreach (NativePerson person in group.Characters) person.Health = null; NativePerson.Reads = 0;
            source = NetCombat.BaselineStream();
            bool yielded; using (IEnumerator<NetMessage> iterator = source.GetEnumerator()) yielded = iterator.MoveNext() && iterator.Current == null;
            check("Native combat pacing: missing native health does not turn a sparse baseline into one full roster scan",
                yielded && NativePerson.Reads <= 128, "yielded=" + yielded + " reads=" + NativePerson.Reads);
        }
        finally
        {
            NetUnits.Unbind(); Restore(combat); Restore(units);
            if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
        }
    }
    private static void Admission(Action<string, bool, string> check)
    {
        var progress = new Progress(); var link = new Link();
        using (var session = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true })
        {
            session.HostOn(link, 0); bool begun = session.BeginBaseline(Frames(progress, 4));
            check("Baseline admission: an unproved host connection cannot start world generation",
                !begun && progress.Built == 0 && link.Sent.Count == 0, "built=" + progress.Built);
        }
    }
    private static void BackpressureAndCancellation(Action<string, bool, string> check)
    {
        var link = new Link { Allow = false }; var progress = new Progress(); int requests = 0;
        using (NetSession session = Host(link))
        {
            session.OnWorldReady = () => { requests++; session.BeginBaseline(Frames(progress, 20)); };
            Ready(session);
            for (int i = 0; i < 30; i++) { Ready(session); session.Tick(0f); }
            check("Baseline backpressure: a full transport retains one frame without eagerly generating the rest or restarting on duplicate WorldReady",
                session.Active && session.SendingBaseline && requests == 1 && progress.Built == 1 && link.Sent.Count == 0,
                "requests=" + requests + " built=" + progress.Built);
            session.SendChat("still connected");
            check("Baseline controls: chat remains responsive while bulk state is backpressured",
                link.Sent.Count == 1 && link.Sent[0].Type == NetMsg.Chat && progress.Built == 1, "sent=" + link.Sent.Count);
            session.Disconnect("fixture cancellation"); int built = progress.Built; session.Tick(1f);
            check("Baseline cancellation: leaving disposes the native iterator and stops further world work",
                progress.Disposed && progress.Built == built && !session.SendingBaseline && session.Phase == NetPhase.Idle,
                "disposed=" + progress.Disposed + " built=" + progress.Built);
        }
        link = new Link { Allow = false }; progress = new Progress();
        using (NetSession session = Host(link))
        {
            session.BeginBaseline(Frames(progress, 2)); byte[] payload = new byte[8192];
            for (int i = 0; i < 2200 && session.Active; i++) session.SendTo(new NetMessage(NetMsg.Groups, payload));
            check("Baseline memory: an unconsumable live-update backlog is bounded and releases its producer on failure",
                session.Phase == NetPhase.Dropped && progress.Disposed && !session.SendingBaseline
                    && session.Reason.Contains("backlog"), "phase=" + session.Phase + " disposed=" + progress.Disposed);
            NetMessage refusal = link.Sent.Find(m => m.Type == NetMsg.Bye);
            string wireReason = refusal == null ? "" : new NetReader(refusal.Payload).Text();
            string visible = (string)typeof(NetPatches).GetMethod("PlainReason", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { wireReason });
            check("Baseline feedback: a backlog refusal names congestion instead of claiming a timeout",
                visible.Contains("积压") && !visible.Contains("超时"), visible);
        }
    }
    private static void Ordering(Action<string, bool, string> check)
    {
        var link = new Link { BlockReady = true }; var progress = new Progress();
        using (NetSession session = Host(link))
        {
            session.BeginBaseline(Frames(progress, 3));
            session.SendTo(new NetMessage(NetMsg.Delta, new byte[] { 42 }));
            for (int i = 0; i < 10; i++) session.Tick(0f);
            bool held = session.SendingBaseline && link.Sent.FindIndex(m => m.Type == NetMsg.BaselineReady) < 0;
            session.SendTo(new NetMessage(NetMsg.Groups, new byte[] { 84 })); link.BlockReady = false;
            for (int i = 0; i < 10 && session.SendingBaseline; i++) session.Tick(0f);
            int marker = link.Sent.FindIndex(m => m.Type == NetMsg.BaselineReady);
            int delta = link.Sent.FindIndex(m => m.Type == NetMsg.Delta), groups = link.Sent.FindIndex(m => m.Type == NetMsg.Groups);
            int units = 0, markers = 0; bool ordered = true;
            foreach (NetMessage message in link.Sent)
            { if (message.Type == NetMsg.Units) ordered &= message.Payload[0] == units++; if (message.Type == NetMsg.BaselineReady) markers++; }
            check("Baseline ordering: queued updates, including updates arriving while the marker is blocked, precede the single ready marker",
                held && progress.Disposed && ordered && units == 3 && markers == 1 && delta > 0 && groups > delta
                    && marker > groups && session.WorldSynchronized && !session.SendingBaseline,
                "units=" + units + " delta=" + delta + " groups=" + groups + " ready=" + marker);
        }
    }
    private static void Fairness(Action<string, bool, string> check)
    {
        var sessions = new List<NetSession>(); var progress = new List<Progress>(); var links = new List<Link>();
        try
        {
            for (int peer = 0; peer < 7; peer++)
            {
                var link = new Link { Allow = peer != 0 }; var work = new Progress(); NetSession session = Host(link);
                sessions.Add(session); progress.Add(work); links.Add(link); session.BeginBaseline(Frames(work, 20));
            }
            for (int frame = 0; frame < 24; frame++) foreach (NetSession session in sessions) session.Tick(0f);
            bool fair = progress[0].Built == 1 && sessions[0].SendingBaseline;
            for (int peer = 1; peer < 7; peer++) fair &= progress[peer].Built == 20 && sessions[peer].WorldSynchronized;
            check("Eight-player baseline fairness: one stalled guest does not block the other six guests",
                fair, "stalledBuilt=" + progress[0].Built + " completed=" + sessions.FindAll(s => s.WorldSynchronized).Count + "/6");
            links[0].Allow = true;
            for (int frame = 0; frame < 24 && sessions[0].SendingBaseline; frame++) sessions[0].Tick(0f);
            check("Eight-player baseline recovery: the stalled guest resumes without duplicate or missing frames",
                progress[0].Built == 20 && sessions[0].WorldSynchronized && links[0].Sent.FindAll(m => m.Type == NetMsg.Units).Count == 20,
                "built=" + progress[0].Built);
        }
        finally { foreach (NetSession session in sessions) session.Dispose(); }
    }
    private static void TcpRecovery(Action<string, bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            using (var peer = new TcpClient())
            {
                peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (var tx = NetLink.Accepted(listener.AcceptTcpClient()))
                using (var rx = NetLink.Accepted(peer))
                using (var host = Host(tx))
                using (var guest = new NetSession(NetRole.Client, "receiving") { Diagnostic = true })
                {
                    guest.JoinOn(rx, 42);
                    typeof(NetSession).GetField("_phase", Hidden).SetValue(guest, NetPhase.Active);
                    var progress = new Progress(); int count = 0; bool ordered = true;
                    const int total = 4096, budget = 32;
                    host.OnWorldReady = () => host.BeginBaseline(Frames(progress, total));
                    guest.OnUnits = m => ordered &= m.Payload[0] == (byte)count++;
                    guest.SendTo(new NetMessage(NetMsg.WorldReady, Array.Empty<byte>()));
                    // The host marks completion when it queues the marker, not when TCP
                    // delivers it. A trickle of single packets must not consume one fake
                    // second each. Allow a partial step only inside the last guest batch.
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    int steps = 0;
                    while (host.Active && guest.Active && !guest.WorldSynchronized && watch.ElapsedMilliseconds < 8000)
                    {
                        host.Tick(0f);
                        if (rx.QueuedMessageCount >= budget
                            || host.WorldSynchronized && total - count < budget && rx.HasPendingMessages)
                        { guest.Tick(1f); steps++; }
                        else if (host.WorldSynchronized || !host.SendingBaseline || progress.Built % 128 == 0) Thread.Yield();
                    }
                    check("Real TCP baseline: sustained dispatch past two minutes still finishes in order",
                        ordered && count == total && guest.WorldSynchronized && host.WorldSynchronized && steps > 120,
                        "count=" + count + " steps=" + steps + " guest=" + guest.Reason + " host=" + host.Reason);
                }
            }
            using (var sender = new TcpClient())
            using (var guest = new NetSession(NetRole.Client, "receiving") { Diagnostic = true })
            {
                sender.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (var link = NetLink.Accepted(listener.AcceptTcpClient()))
                {
                    guest.JoinOn(link, 42);
                    typeof(NetSession).GetField("_phase", Hidden).SetValue(guest, NetPhase.Active);
                    bool delivered = false;
                    guest.OnSnapshot = message => delivered = message.Payload.Length == 2 && message.Payload[1] == 17;
                    var stream = sender.GetStream();
                    stream.Write(new byte[] { 0, 0, 0, 3, NetMsg.Snapshot }, 0, NetLink.HeaderBytes);
                    bool started = SpinWait.SpinUntil(() => link.QueuedMessageCount > 0, 2000);
                    guest.Tick(13f);
                    if (guest.Active)
                    {
                        stream.Write(new byte[] { 12, 17 }, 0, 2);
                        SpinWait.SpinUntil(() => link.HasPendingMessages, 2000);
                        guest.Tick(0.01f); guest.Tick(13f);
                    }
                    check("Real TCP baseline: a partial frame survives a hitch and subsequent silence still expires",
                        started && delivered && !guest.Active && guest.Reason.Contains("silent"), "delivered=" + delivered);
                }
            }
            using (var peer = new TcpClient())
            {
                peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (TcpClient socket = listener.AcceptTcpClient())
                using (var link = new NetLink())
                using (NetLink receiver = NetLink.Accepted(peer))
                {
                    typeof(NetLink).GetField("_client", Hidden).SetValue(link, socket);
                    typeof(NetLink).GetField("_stream", Hidden).SetValue(link, socket.GetStream());
                    typeof(NetLink).GetField("_connected", Hidden).SetValue(link, true);
                    var progress = new Progress();
                    using (NetSession session = Host(link))
                    {
                        link.Send(new NetMessage(NetMsg.Welcome, new byte[0]));
                        // The held writer must admit a full first frame after the handshake.
                        session.BeginBaseline(Frames(progress, 3, 2 * 1024 * 1024));
                        for (int frame = 0; frame < 20; frame++) session.Tick(0f);
                        session.SendChat("control during TCP backpressure");
                        check("Real TCP baseline: a held writer applies backpressure without disconnecting or generating all remaining frames",
                            link.Connected && session.Active && progress.Built == 2 && link.QueuedOutboundBytes < NetLink.MaxQueuedOutboundBytes,
                            "connected=" + link.Connected + " built=" + progress.Built + " queuedBytes=" + link.QueuedOutboundBytes);
                        var writer = new Thread(() => typeof(NetLink).GetMethod("WriteLoop", Hidden).Invoke(link, null)); writer.IsBackground = true;
                        typeof(NetLink).GetField("_writer", Hidden).SetValue(link, writer);
                        typeof(NetLink).GetField("_writerStarted", Hidden).SetValue(link, true); writer.Start();
                        var received = new List<NetMessage>(); DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                        while (DateTime.UtcNow < deadline)
                        {
                            session.Tick(0f); NetMessage message; while (receiver.TryReceive(out message)) received.Add(message);
                            if (received.Exists(m => m.Type == NetMsg.BaselineReady)) break; Thread.Sleep(1);
                        }
                        int units = 0, markers = 0; bool ordered = true; int lastUnit = -1, markerAt = -1;
                        for (int i = 0; i < received.Count; i++)
                        {
                            NetMessage message = received[i];
                            if (message.Type == NetMsg.Units) { ordered &= message.Payload.Length == 2 * 1024 * 1024 && message.Payload[0] == units++; lastUnit = i; }
                            if (message.Type == NetMsg.BaselineReady) { markers++; markerAt = i; }
                        }
                        int chatAt = received.FindIndex(m => m.Type == NetMsg.Chat);
                        check("Real TCP baseline: queued chat passes unsent world data but never the welcome",
                            received.FindIndex(m => m.Type == NetMsg.Welcome) >= 0
                                && received.FindIndex(m => m.Type == NetMsg.Welcome) < chatAt
                                && chatAt < received.FindIndex(m => m.Type == NetMsg.Units),
                            "order=" + string.Join(",", received.ConvertAll(m => m.Type.ToString())));
                        check("Real TCP baseline: releasing the writer delivers every full frame once and ready only after the final frame",
                            link.Connected && receiver.Connected && units == 3 && ordered && markers == 1 && markerAt > lastUnit
                                && received.Exists(m => m.Type == NetMsg.Chat),
                            "units=" + units + " marker=" + markerAt + " lastUnit=" + lastUnit + " connected=" + link.Connected);
                    }
                }
            }
        }
        finally { listener.Stop(); }
    }
    private static void TcpLargeFrameControl(Action<string, bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using (var peer = new TcpClient())
            {
                peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (TcpClient socket = listener.AcceptTcpClient())
                using (var link = new NetLink())
                {
                    // Hold the writer so the queued snapshot cannot drain before the heartbeat.
                    typeof(NetLink).GetField("_client", Hidden).SetValue(link, socket);
                    typeof(NetLink).GetField("_stream", Hidden).SetValue(link, socket.GetStream());
                    typeof(NetLink).GetField("_connected", Hidden).SetValue(link, true);
                    int frameBytes = NetLink.MaxQueuedOutboundBytes - 1;
                    bool accepted = link.TrySend(new NetMessage(NetMsg.Snapshot, new byte[frameBytes - NetLink.HeaderBytes]));
                    link.Send(NetMessage.Ping(1));
                    bool reserved = accepted && link.Connected && link.QueuedOutboundBytes == frameBytes + NetLink.HeaderBytes + 2;
                    bool refused = !link.TrySend(new NetMessage(NetMsg.Snapshot, new byte[1]));
                    check("Real TCP baseline: a near-limit snapshot leaves room for a heartbeat but not more bulk data",
                        reserved && refused && link.Connected, "accepted=" + accepted + " connected=" + link.Connected);

                    bool byeAccepted = link.TrySend(new NetMessage(NetMsg.Bye, new NetWriter().Text("large frame closure").Build()));
                    var fifo = (System.Collections.IEnumerable)typeof(NetLink).GetField("_outbox", Hidden).GetValue(link);
                    var types = new List<byte>();
                    foreach (NetMessage queued in fifo) types.Add(queued.Type);
                    check("Real TCP baseline: a short close reason shares the bounded reserve and stays behind the world frame",
                        byeAccepted && types.Count == 2 && types[0] == NetMsg.Snapshot && types[1] == NetMsg.Bye && link.Connected,
                        "accepted=" + byeAccepted + " fifo=" + string.Join(",", types));

                    var control = new NetMessage(NetMsg.Chat, new byte[4096 - NetLink.HeaderBytes]);
                    int controls = 0;
                    while (controls < 16 && link.TrySend(control)) controls++;
                    check("Real TCP baseline: a large snapshot has a bounded short-control allowance",
                        controls == 15 && !link.TrySend(control)
                            && !link.TrySend(new NetMessage(NetMsg.Bye, new byte[4096 - NetLink.HeaderBytes])) && link.Connected,
                        "controls=" + controls + " bytes=" + link.QueuedOutboundBytes);
                }
            }
            using (var peer = new TcpClient())
            {
                peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (TcpClient socket = listener.AcceptTcpClient())
                using (var link = new NetLink())
                using (NetLink receiver = NetLink.Accepted(peer))
                {
                    typeof(NetLink).GetField("_client", Hidden).SetValue(link, socket);
                    typeof(NetLink).GetField("_stream", Hidden).SetValue(link, socket.GetStream());
                    typeof(NetLink).GetField("_connected", Hidden).SetValue(link, true);
                    int payloadBytes = NetLink.MaxQueuedOutboundBytes - NetLink.HeaderBytes - 1;
                    bool accepted = link.TrySend(new NetMessage(NetMsg.Snapshot, new byte[payloadBytes]));
                    link.Send(new NetMessage(NetMsg.Bye, new NetWriter().Text("large frame closure").Build()));
                    bool admitted = accepted && link.Connected;
                    var writer = new Thread(() => typeof(NetLink).GetMethod("WriteLoop", Hidden).Invoke(link, null)) { IsBackground = true };
                    typeof(NetLink).GetField("_writer", Hidden).SetValue(link, writer);
                    typeof(NetLink).GetField("_writerStarted", Hidden).SetValue(link, true);
                    writer.Start();
                    link.CloseAfterFlush();
                    var received = new List<NetMessage>();
                    DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < deadline)
                    {
                        NetMessage message;
                        while (receiver.TryReceive(out message)) received.Add(message);
                        if (received.Exists(m => m.Type == NetMsg.Bye)) break;
                        Thread.Sleep(1);
                    }
                    writer.Join(2000);
                    check("Real TCP close: a large world frame reaches the peer before the complete close reason",
                        admitted && received.Count == 2 && received[0].Type == NetMsg.Snapshot
                            && received[0].Payload.Length == payloadBytes && received[1].Type == NetMsg.Bye
                            && new NetReader(received[1].Payload).Text() == "large frame closure" && !writer.IsAlive,
                        "admitted=" + admitted + " received=" + received.Count + " error=" + link.LastError);
                }
            }
            using (var peer = new TcpClient())
            {
                peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (TcpClient socket = listener.AcceptTcpClient())
                using (var link = new NetLink())
                {
                    typeof(NetLink).GetField("_client", Hidden).SetValue(link, socket);
                    typeof(NetLink).GetField("_stream", Hidden).SetValue(link, socket.GetStream());
                    typeof(NetLink).GetField("_connected", Hidden).SetValue(link, true);
                    var frame = new NetMessage(NetMsg.Snapshot, new byte[NetLink.MaxQueuedOutboundBytes / 2 - NetLink.HeaderBytes]);
                    link.Send(frame);
                    link.Send(frame);
                    check("Real TCP baseline: ordinary frames cannot borrow the large-frame control allowance",
                        link.QueuedOutboundBytes == NetLink.MaxQueuedOutboundBytes && !link.TrySend(NetMessage.Ping(1)) && link.Connected,
                        "bytes=" + link.QueuedOutboundBytes + " connected=" + link.Connected);
                }
            }
        }
        finally { listener.Stop(); }
    }

    private static void TcpReceiveBackpressure(Action<string, bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using (var peer = new TcpClient())
            {
                peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using (TcpClient socket = listener.AcceptTcpClient())
                using (var link = NetLink.Accepted(socket))
                {
                    NetworkStream stream = peer.GetStream();
                    string writerError = null;
                    var writer = new Thread(() =>
                    {
                        try
                        {
                            byte[] payload = new byte[1024];
                            byte[] frame = new byte[NetLink.HeaderBytes + payload.Length];
                            frame[2] = 4; frame[3] = 1; frame[4] = NetMsg.Snapshot;
                            for (int i = 0; i < 2048; i++) stream.Write(frame, 0, frame.Length);
                        }
                        catch (Exception error) { writerError = error.Message; }
                    }) { IsBackground = true };
                    writer.Start();
                    SpinWait.SpinUntil(() => !link.Connected || link.QueuedMessageCount >= 512, 3000);
                    Thread.Sleep(150);
                    bool stayedConnected = link.Connected;
                    int received = 0;
                    DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < deadline && received < 2048)
                    {
                        NetMessage message;
                        while (link.TryReceive(out message))
                            if (message.Type == NetMsg.Snapshot) received++;
                        if (!link.Connected) break;
                        Thread.Sleep(1);
                    }
                    writer.Join(2000);
                    check("Real TCP receive queue: overflow pauses the reader instead of disconnecting the room",
                        stayedConnected && link.Connected && received == 2048 && writerError == null,
                        "stayed=" + stayedConnected + " connected=" + link.Connected + " received=" + received
                            + " writer=" + (writerError ?? "ok") + " link=" + link.LastError);
                }
            }
        }
        finally { listener.Stop(); }
    }

    private static void SteamDeadline(Action<string, bool, string> check, List<byte[]> packets, bool keepAdvancing)
    {
        using (var sender = new SteamLink(1234, true, 42))
        using (var receiver = new SteamLink(4321, false, 42))
        using (var guest = new NetSession(NetRole.Client, "receiving") { Diagnostic = true })
        {
            guest.JoinOn(receiver, 42);
            typeof(NetSession).GetField("_phase", Hidden).SetValue(guest, NetPhase.Active);
            guest.SendTo(new NetMessage(NetMsg.WorldReady, Array.Empty<byte>()));
            int elapsed = 0;
            for (int batch = 1; batch <= 62 && guest.Active; batch++)
            {
                packets.Clear();
                if (keepAdvancing || batch == 1)
                    for (int i = 0; i < 128; i++)
                        sender.Send(new NetMessage(NetMsg.Snapshot, new NetWriter().I32(batch * 128 + i).Build()));
                sender.Send(new NetMessage(NetMsg.BaselineProgress, new NetWriter().I32(keepAdvancing ? batch : 1).Build()));
                sender.Send(NetMessage.Ping(1));
                foreach (var packet in packets) receiver.Consume(packet, packet.Length);
                guest.Tick(10f); elapsed += 10;
                for (int drain = 0; drain < 5 && guest.Active && receiver.HasPendingMessages; drain++) guest.Tick(0f);
            }
            check(keepAdvancing ? "Steam baseline: progress without a marker is still bounded by the transfer deadline"
                                : "Steam baseline: repeating a checkpoint and heartbeats cannot extend a stalled transfer",
                guest.Reason.Contains("marker not received") && (keepAdvancing ? elapsed > 590 && elapsed <= 620 : elapsed <= 140),
                "elapsed=" + elapsed + " reason=" + guest.Reason);
        }
    }

    private static void SteamFlow(Action<string, bool, string> check)
    {
        bool running = Steamworks.SteamAPI.Running; var previous = Steamworks.SteamNetworking.SendPacket;
        var closed = new HashSet<ulong>(Steamworks.SteamNetworking.Closed);
        var packets = new List<byte[]>();
        try
        {
            Steamworks.SteamAPI.Running = true; SteamBridge.Rebond();
            Steamworks.SteamNetworking.SendPacket = (id, data, count, kind, channel) =>
            {
                if (id.m_SteamID == 1234) { byte[] copy = new byte[count]; Buffer.BlockCopy(data, 0, copy, 0, copy.Length); packets.Add(copy); }
                return true;
            };
            byte[] firstBulk = null;
            using (var sender = new SteamLink(1234, false))
            using (var receiver = new SteamLink(4321, true))
            {
                var payload = new byte[SteamBridge.ChunkBytes * 5 + 17];
                for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);
                bool queued = sender.TrySend(new NetMessage(NetMsg.StructureState, payload));
                queued &= sender.TrySend(new NetMessage(NetMsg.BaselineReady, new byte[0]));
                int largestBulk = 0, dataMessages = 0, readyAt = -1, dataAt = -1, position = 0; bool equal = true;
                for (int frame = 0; frame < 8; frame++)
                {
                    packets.Clear(); sender.Tick(0f); int bulk = 0;
                    foreach (byte[] packet in packets)
                    {
                        if (((packet[6] << 8) | packet[7]) > 1)
                        { bulk++; if (firstBulk == null) firstBulk = packet; }
                        receiver.Consume(packet, packet.Length);
                    }
                    largestBulk = Math.Max(largestBulk, bulk);
                    NetMessage message;
                    while (receiver.TryReceive(out message))
                    {
                        if (message.Type == NetMsg.StructureState)
                        {
                            dataAt = position; dataMessages++; equal &= message.Payload.Length == payload.Length;
                            for (int i = 0; equal && i < payload.Length; i++) equal &= message.Payload[i] == payload[i];
                        }
                        if (message.Type == NetMsg.BaselineReady) readyAt = position; position++;
                    }
                    // Low frame rate is permitted while new chunks continue arriving.
                    // It must expire only stalled assemblies, not productive ones.
                    if (readyAt < 0) receiver.Tick(8f);
                    if (readyAt >= 0) break;
                }
                check("Steam baseline pacing: one tick performs at most two bulk API sends",
                    queued && largestBulk <= 2, "largestBulk=" + largestBulk);
                check("Steam baseline progress: a slow but progressing frame reassembles completely before its ready marker",
                    dataMessages == 1 && equal && dataAt >= 0 && readyAt > dataAt,
                    "dataMessages=" + dataMessages + " dataAt=" + dataAt + " readyAt=" + readyAt);
            }
            using (var receiver = new SteamLink(4321, true, SteamLink.PacketEpoch(firstBulk, firstBulk.Length)))
            {
                // The first Tick follows Pump in the same frame. Measure expiry from that arrival.
                receiver.Consume(firstBulk, firstBulk.Length); receiver.Tick(0f);
                receiver.Consume(firstBulk, firstBulk.Length); receiver.Tick(8f);
                bool waiting = receiver.BufferedBytes > 0;
                receiver.Consume(firstBulk, firstBulk.Length); receiver.Tick(8f);
                check("Steam reassembly expiry: duplicate packets cannot pin an assembly with no new progress",
                    waiting && receiver.Connected && receiver.BufferedBytes == 0, "bufferedBytes=" + receiver.BufferedBytes);
            }
            using (var receiver = new SteamLink(4321, true, SteamLink.PacketEpoch(firstBulk, firstBulk.Length)))
            using (var guest = new NetSession(NetRole.Client, "receiving") { Diagnostic = true })
            {
                guest.JoinOn(receiver, 42);
                typeof(NetSession).GetField("_phase", Hidden).SetValue(guest, NetPhase.Active);
                receiver.Consume(firstBulk, firstBulk.Length); guest.Tick(25f);
                bool transferring = guest.Active;
                receiver.Consume(firstBulk, firstBulk.Length); guest.Tick(13f);
                check("Steam baseline: a new fragment keeps the guest connected but duplicates do not",
                    transferring && !guest.Active && guest.Reason.Contains("silent"), "transferring=" + transferring);
            }
            SteamDeadline(check, packets, false);
            SteamDeadline(check, packets, true);
            packets.Clear();
            using (var sender = new SteamLink(1234, false))
            {
                var large = new NetMessage(NetMsg.Snapshot, new byte[3 * 1024 * 1024]);
                bool first = sender.TrySend(large), second = sender.TrySend(large);
                check("Steam baseline backpressure: a full native send queue refuses another legal frame without closing the connection",
                    first && !second && sender.Connected && packets.Count == 0, "first=" + first + " second=" + second);
                sender.Dispose(); sender.Tick(0f);
                check("Steam baseline cancellation: leaving cannot transmit a previously queued bulk frame",
                    packets.Count == 0, "packets=" + packets.Count);
            }
            using (var sender = new SteamLink(1234, false))
            {
                sender.TrySend(new NetMessage(NetMsg.Snapshot, new byte[SteamBridge.ChunkBytes * 3]));
                Steamworks.SteamNetworking.SendPacket = (id, data, count, kind, channel) => false; sender.Tick(0f);
                check("Steam baseline refusal: a rejected reliable native send closes and releases the incomplete frame",
                    sender.Closed, "closed=" + sender.Closed);
            }
        }
        finally
        {
            Steamworks.SteamNetworking.SendPacket = previous; Steamworks.SteamAPI.Running = running; SteamBridge.Rebond();
            Steamworks.SteamNetworking.Closed.Clear(); foreach (ulong id in closed) Steamworks.SteamNetworking.Closed.Add(id);
        }
    }
    private static IEnumerable<NetMessage> FailingSource(Progress progress)
    {
        try { yield return null; throw new InvalidOperationException("native fixture generation failure"); }
        finally { progress.Disposed = true; }
    }
    private static void SourceFailure(Action<string, bool, string> check)
    {
        var link = new Link(); var progress = new Progress();
        using (NetSession session = Host(link))
        {
            session.BeginBaseline(FailingSource(progress)); session.Tick(0f);
            NetMessage refusal = link.Sent.Find(m => m.Type == NetMsg.Bye);
            string wireReason = refusal == null ? "" : new NetReader(refusal.Payload).Text();
            string visible = (string)typeof(NetPatches).GetMethod("PlainReason", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { wireReason });
            check("Baseline source failure: a native generation exception disposes the producer without sending a false ready marker",
                session.Phase == NetPhase.Dropped && progress.Disposed && link.Sent.FindAll(m => m.Type == NetMsg.BaselineReady).Count == 0,
                "phase=" + session.Phase + " disposed=" + progress.Disposed);
            check("Baseline source feedback: the player sees host generation failure instead of a network timeout",
                visible.Contains("生成") && visible.Contains("房主") && !visible.Contains("超时"), visible);
        }
    }
}
