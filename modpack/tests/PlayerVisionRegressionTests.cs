using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class PlayerVisionRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static Type _vision;
    private static object Call(string name, params object[] args)
    { return _vision?.GetMethods(Flags).SingleOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length)?.Invoke(null, args); }
    private static bool See(string owner, float x, float z)
    { return !object.Equals(Call("CanSee", owner, x, z), false); }
    private sealed class Group : UnityEngine.Object
    {
        public string Fraction { get { return "Player"; } }
        public Vector3 Position { get; set; }
        public readonly List<Person> Characters = new List<Person>();
        public readonly Pointer Pointer = new Pointer();
        public bool NativeVisible = true;
        public bool IsVisible() { return NativeVisible; }
    }
    private sealed class Part { public Display gameObject = new Display(); }
    private sealed class Display
    {
        public bool activeSelf = true;
        public void SetActive(bool active) { activeSelf = active; }
    }
    private sealed class Person
    {
        public readonly Part View = new Part();
        public bool IsInsideEnterable() { return false; }
    }
    private sealed class Pointer
    {
        public bool Visible = true;
        public void HideImmediately() { Visible = false; }
        public void ShowImmediately() { Visible = true; }
    }
    private sealed class Finder
    {
        public struct Observer { public Vector3 Position; public float Radius; }
        public int Count;
        public void Add(Observer observer) { Count++; }
    }
    private sealed class Fog
    {
        public int Count;
        public void Add(Vector3 position, float radius) { Count++; }
    }
    private sealed class Eye : UnityEngine.Object
    {
        private readonly Finder _fogOfWarObserversCountFinder;
        private readonly Fog _fogOfWarUnitsVoid;
        public readonly Group Source;
        public float Radius { get; set; } = 50;
        public bool DetectionEnabled { get; set; } = true;
        public Eye(Group source, Finder finder, Fog fog)
        { Source = source; _fogOfWarObserversCountFinder = finder; _fogOfWarUnitsVoid = fog; }
        public object GetComponentInParent(Type type) { return type == typeof(Group) ? Source : null; }
        public void CustomUpdate(Vector3 position)
        {
            if (object.Equals(Call("ObserverPrefix", this, position), false)) return;
            _fogOfWarObserversCountFinder.Add(new Finder.Observer { Position = position, Radius = Radius });
            _fogOfWarUnitsVoid.Add(position, Radius);
        }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        _vision = typeof(NetGroups).Assembly.GetType("IFZ.ModPack.NetVision");
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Flags).GetValue(null);
        var old = new Dictionary<string, Type>(resolved);
        object oldCount = typeof(ReflectionUtil).GetField("_assemblyCount", Flags).GetValue(null);
        var peers = NetPeerRegistry.Snapshot();
        var oldBases = NetBases.Export();
        var oldStructures = NetCoop.ExportStructureOwners();
        bool hosting = true, active = true;
        try
        {
            resolved["Gameplay.FogOfWar.FogOfWarObserver"] = typeof(Eye);
            resolved["Gameplay.FogOfWar.FogOfWarObserversCountFinder"] = typeof(Finder);
            resolved["Gameplay.FogOfWar.FogOfWarUnitsVoid"] = typeof(Fog);
            resolved["Gameplay.Units.Group"] = typeof(Group);
            NetPeerRegistry.Reset(); NetCoop.Reset(); NetPact.Reset();
            for (int i = 0; i < 3; i++) NetPeerRegistry.Join("视野玩家" + i, "vision-" + i);
            typeof(ReflectionUtil).GetField("_assemblyCount", Flags).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            Call("Apply", (Func<string>)(() => "p0"), (Func<bool>)(() => active), (Func<bool>)(() => hosting));
            Group mine = NewGroup("p0", 0), other = NewGroup("p1", 400);
            var finder = new Finder(); var fog = new Fog();
            var myEye = new Eye(mine, finder, fog); var otherEye = new Eye(other, finder, fog);
            myEye.CustomUpdate(mine.Position); otherEye.CustomUpdate(other.Position);
            check("Player vision: the host retains both simulation observers but renders only its own fog void",
                finder.Count == 2 && fog.Count == 1, "simulation=" + finder.Count + " localFog=" + fog.Count);
            check("Player vision: neutral players do not reveal each other's remote map",
                See("p0", 10, 0) && !See("p0", 400, 0) && See("p1", 410, 0), "separate observation circles");
            NetPact.SetTruce("p0", "p1", false);
            check("Player vision: declaring war does not grant remote scouting",
                !See("p0", 400, 0), "peace and war both require a real observer");
            NetPact.SetTruce("p0", "p1", true);
            NetPact.TryOfferAlliance("p0", "p1"); NetPact.TryAcceptAlliance("p1", "p0");
            check("Player vision: an accepted alliance shares existing scouting immediately",
                See("p0", 400, 0), "allied circles are evaluated against current diplomacy");
            NetPact.LeaveAlliance("p0");
            check("Player vision: leaving an alliance revokes the shared observation source",
                !See("p0", 400, 0), "no stale allied sensor cache");
            NetBases.Reset();
            NetBases.Register("vision-hidden-base", "p1", 400f, 0f, null);
            NetCoop.RegisterControlledStructure("vision-hidden-building", "p1", 450f, 0f, null);
            NetMessage roster = NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs());
            NetMessage scopedRoster = Call("FilterFor", "p0", roster) as NetMessage ?? roster;
            NetCmd.RoomState localRoster = NetCmd.DecRoster(scopedRoster.Payload);
            check("Player vision: the room roster does not disclose remote base coordinates or hidden building ownership",
                localRoster.Bases.All(b => b.Key != "vision-hidden-base")
                    && !localRoster.Structures.ContainsKey("vision-hidden-building")
                    && localRoster.Seats.Count == 3,
                "seat identities are public; asset locations stay recipient-scoped");
            NetMessage hiddenBuildings = NetCmd.EncBuildings(new List<BuildingOp> {
                new BuildingOp { Op = BuildingOp.OpCreate, Key = "vision-hidden-building", DraftId = "warehouse", X = 450f, Z = 0f }
            });
            NetMessage scopedBuildings = Call("FilterFor", "p0", hiddenBuildings) as NetMessage;
            check("Player vision: a hidden building create packet is removed before reaching the guest",
                scopedBuildings != null && NetCmd.DecBuildings(scopedBuildings.Payload).Count == 0,
                "the roster and world-change channels share one view rule");
            NetBases.Import(oldBases); NetCoop.ImportStructureOwners(oldStructures);
            hosting = false; finder.Count = fog.Count = 0;
            myEye.CustomUpdate(mine.Position); otherEye.CustomUpdate(other.Position);
            check("Player vision: the guest's native fog finder excludes foreign observation sources",
                finder.Count == 1 && fog.Count == 1, "guest simulation=" + finder.Count + " localFog=" + fog.Count);
            hosting = true;
            Group hidden = NewGroup("p2", 420); hidden.Characters.Add(new Person());
            Call("PresentGroup", hidden);
            check("Player vision: hiding a remote group changes its renderer and pointer without disabling host simulation",
                hidden.NativeVisible && !hidden.Characters[0].View.gameObject.activeSelf && !hidden.Pointer.Visible,
                "nativeVisible=" + hidden.NativeVisible + " model=" + hidden.Characters[0].View.gameObject.activeSelf);
            hidden.Position = new Vector3(15, 0, 0); Call("PresentGroup", hidden);
            check("Player vision: a group entering local scouting regains its original native presentation",
                hidden.Characters[0].View.gameObject.activeSelf && hidden.Pointer.Visible && hidden.NativeVisible,
                "native visibility and simulation flags are never rewritten");
            var groups = new List<GroupState> {
                new GroupState { Id = "far", Owner = "p1", X = 400 },
                new GroupState { Id = "near", Owner = "p2", X = 15 },
                new GroupState { Id = "own", Owner = "p0", X = 900 }
            };
            NetMessage packet = NetCmd.EncGroups(groups);
            NetMessage filtered = Call("FilterFor", "p0", packet) as NetMessage ?? packet;
            var received = NetCmd.DecGroups(filtered.Payload);
            check("Player vision: outgoing squad positions include owned and observed squads and exclude remote opponents",
                received.Count == 2 && received.Any(g => g.Id == "own") && received.Any(g => g.Id == "near")
                    && !received.Any(g => g.Id == "far") && NetCmd.DecGroups(packet.Payload).Count == 3,
                "another recipient's packet must remain untouched");
            packet = NetCmd.EncUnits(new List<UnitState> {
                new UnitState { Id = "far-person", Owner = "p1", X = 400 },
                new UnitState { Id = "near-person", Owner = "p2", X = 15 },
                new UnitState { Id = "own-person", Owner = "p0", X = 900 }
            });
            filtered = Call("FilterFor", "p0", packet) as NetMessage ?? packet;
            check("Player vision: the per-person channel obeys the same recipient scouting rule",
                NetCmd.DecUnits(filtered.Payload).Count == 2, "unit channel cannot bypass group filtering");
            var delta = new NetDelta { Source = () => new List<UnitSample> {
                new UnitSample { Id = 901, X = 400, Count = 1 },
                new UnitSample { Id = 902, X = 15, Count = 1 } } };
            packet = delta.BuildSnapshot(); filtered = Call("FilterFor", "p0", packet) as NetMessage ?? packet;
            var mirror = new NetDelta(); mirror.ApplySnapshot(filtered);
            check("Player vision: a full movement snapshot cannot disclose unscouted positions",
                mirror.KnownIds.SequenceEqual(new[] { 902 }), "filtered snapshots use the unchanged native wire records");
            WaveRetirement(check);
            var stationary = new NetDelta { Source = () => new List<UnitSample> {
                new UnitSample { Id = 902, X = 15, Count = 1 } } };
            NetMessage initial = stationary.BuildSnapshot();
            var revocation = new NetDelta();
            revocation.ApplySnapshot(Call("FilterFor", "p0", initial) as NetMessage ?? initial);
            myEye.DetectionEnabled = false;
            Call("SightFor", "p0", new List<GroupState>(),
                new List<UnitSample> { new UnitSample { Id = 902, X = 15, Count = 1 } }, true);
            NetMessage revoke = Call("TakeMovementRevocations", "p0") as NetMessage;
            if (revoke != null) revocation.ApplyDelta(Call("FilterFor", "p0", revoke) as NetMessage ?? revoke);
            NetMessage stationaryTick = stationary.BuildDelta();
            revocation.ApplyDelta(Call("FilterFor", "p0", stationaryTick) as NetMessage ?? stationaryTick);
            check("Player vision: losing scouting removes stationary movement markers without another position update",
                !revocation.KnownIds.Contains(902), "a departing observer must also revoke unchanged enemies");
            myEye.DetectionEnabled = true;
            NetMessage sight = Call("SightFor", "p0", groups, true) as NetMessage;
            hosting = false;
            if (sight != null) Call("Receive", sight);
            Call("NoteGroup", "near", hidden);
            hosting = true; groups[1].X = 400;
            sight = Call("SightFor", "p0", groups, false) as NetMessage;
            hosting = false;
            if (sight != null) Call("Receive", sight);
            Call("PresentGroup", hidden);
            check("Player vision: a host visibility revocation hides an enemy at its last received position",
                sight != null && !hidden.Pointer.Visible && hidden.NativeVisible,
                "withholding future position packets alone would leave a ghost at the old visible position");
            bool rejected = false;
            try { Call("Receive", new NetMessage(29, new NetWriter().I32(int.MaxValue).U16(65535).Build())); }
            catch (TargetInvocationException) { rejected = true; }
            check("Player vision: malformed visibility state is rejected before replacing the current view",
                rejected && object.Equals(Call("Visible", hidden), false), "bounded, atomic visibility updates");
            active = false; Call("Tick", 1f);
            check("Player vision: leaving a session restores the original native model and pointer",
                hidden.Characters[0].View.gameObject.activeSelf && hidden.Pointer.Visible && hidden.NativeVisible,
                "presentation cleanup preserves the underlying world");
        }
        finally
        {
            Call("RemoveAll");
            resolved.Clear(); foreach (var pair in old) resolved[pair.Key] = pair.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount", Flags).SetValue(null, oldCount);
            NetPact.Reset(); NetCoop.Reset(); NetPeerRegistry.ApplyRoster(peers); GameBridge.ClearResolveCache();
            NetBases.Import(oldBases); NetCoop.ImportStructureOwners(oldStructures);
        }
    }

    private static void WaveRetirement(Action<string, bool, string> check)
    {
        var first = new WaveState { Id = "vision-retirement-wave" };
        first.Groups.Add(new WaveGroup { HostGroupId = "wave-a", Draft = "inf_human", Members = 4, X = 15 });
        first.Groups.Add(new WaveGroup { HostGroupId = "wave-b", Draft = "inf_human", Members = 3, X = 16 });
        NetMessage packet = NetCmd.EncWave(first);
        NetMessage initial = Call("FilterFor", "p0", packet) as NetMessage ?? packet;
        first.Groups.RemoveAt(1); first.Groups[0].X = 400;
        packet = NetCmd.EncWave(first);
        NetMessage changed = Call("FilterFor", "p0", packet) as NetMessage;
        WaveState state = changed == null ? null : NetCmd.DecWave(changed.Payload);
        check("Player vision: wave membership retires dead groups without updating hidden survivors",
            NetCmd.DecWave(initial.Payload).Groups.Count == 2 && state != null
                && state.Partial && state.Groups.Count == 0 && state.Retired.SequenceEqual(new[] { "wave-b" }),
            "off-screen retirement must neither leak a new position nor leave dead mirror bodies");
        first.Groups.Clear(); packet = NetCmd.EncWave(first);
        changed = Call("FilterFor", "p0", packet) as NetMessage;
        check("Player vision: a known wave still receives its final empty retirement packet",
            changed != null && NetCmd.DecWave(changed.Payload).Groups.Count == 0, "the native wave owns its cleanup");
    }

    private static Group NewGroup(string owner, float x)
    {
        var group = new Group { Position = new Vector3(x, 0, 0) };
        NetCoop.NoteSquadOwner(NetHost.HandleOf(group), owner);
        return group;
    }
}
