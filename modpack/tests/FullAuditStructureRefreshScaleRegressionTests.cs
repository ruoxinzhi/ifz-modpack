using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditStructureRefreshScaleRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Draft { public string Id = "bld_factory"; }
    private sealed class Machine
    {
        public bool IsCompleted = true, IsRepairing, IsRuined, IsConstructing;
    }
    private sealed class Health
    {
        public float Hp = 53f, MaxHp = 100f;
        public void SetHp(float value) { Hp = value; }
    }
    private sealed class Body : UnityEngine.Object
    {
        public readonly string Key;
        public readonly Draft Draft = new Draft();
        public readonly Machine StateMachine = new Machine();
        public readonly Health Health = new Health();
        public int Reads;
        public Body(string key) { Key = key; }
        public string GetId() { Reads++; return Key; }
    }
    private sealed class City : IEnumerable
    {
        public readonly List<Body> Values = new List<Body>();
        public int Visits;
        public IEnumerator GetEnumerator()
        { foreach (Body body in Values) { Visits++; yield return body; } }
    }
    private sealed class NativeBuildings
    {
        public readonly City Buildings = new City();
        public readonly List<Body> BuildingsWithInteraction = new List<Body>();
        public readonly Dictionary<long, Body> Index = new Dictionary<long, Body>();
        public IReadOnlyDictionary<long, Body> BuildingsToId { get { return Index; } }
        public void Add(long id, Body body) { Index.Add(id, body); Buildings.Values.Add(body); }
        public void Remove(long id) { Body body = Index[id]; Index.Remove(id); Buildings.Values.Remove(body); }
    }
    private sealed class LegacyBuildings { public readonly List<Body> Buildings = new List<Body>(); }
    private sealed class NativeRouter
    {
        public object BuildingsController, GatesController;
    }
    private sealed class GateController { public readonly List<Body> GatesList = new List<Body>(); public IEnumerable Gates { get { return GatesList; } } }

    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetStructureOrders).GetFields(Static))
            if (!field.IsInitOnly && !field.IsLiteral && field.IsPublic) saved[field] = field.GetValue(null);
        var homes = NetBases.Export(); var owners = NetCoop.ExportStructureOwners();
        float beforeTime = UnityEngine.Time.unscaledTime;
        UnityEngine.Object[] scenes; bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out scenes);
        try
        {
            NetBases.Reset(); NetCoop.ImportStructureOwners(new Dictionary<string, string>());
            NetStructureOrders.Reset(); NetStructureOrders.Active = () => true; NetStructureOrders.GuestMode = () => false;
            NetStructureOrders.Snapshot = null;
            NativeBuildings city = MakeCity(30000);
            var own = new Body("50001"); var repair = new Body("50002");
            repair.StateMachine.IsCompleted = false; repair.StateMachine.IsRepairing = true;
            var ruined = new Body("50003"); ruined.StateMachine.IsCompleted = false; ruined.StateMachine.IsRuined = true;
            var scaffold = new Body("50004"); scaffold.StateMachine.IsCompleted = false; scaffold.StateMachine.IsConstructing = true;
            var home = new Body("50005");
            city.Add(50001, own); city.Add(50002, repair); city.Add(50003, ruined); city.Add(50004, scaffold); city.Add(50005, home);
            var gate = new Body("gate-standalone"); var gates = new GateController(); gates.GatesList.Add(gate);
            SetScene(city, gates);
            var registered = new Dictionary<string, string> { { own.Key, "p1" }, { repair.Key, "p1" },
                { ruined.Key, "p1" }, { scaffold.Key, "p2" }, { gate.Key, "p2" }, { "999999", "p1" }, { "malformed-native-id", "p1" } };
            NetCoop.ImportStructureOwners(registered); NetBases.Register(home.Key, "p0", 0f, 0f, home);
            city.BuildingsWithInteraction.Add(scaffold);
            var active = NetConstructionOrders.Active; var guest = NetConstructionOrders.GuestMode;
            try
            {
                NetConstructionOrders.Reset(); NetConstructionOrders.Active = () => true;
                NetConstructionOrders.GuestMode = () => false;
                NetConstructionOrders.Tick();
                check("City refresh: periodic construction examines the active site without walking 30000 empty buildings",
                    city.Buildings.Visits == 0 && scaffold.Reads > 0,
                    "city visits=" + city.Buildings.Visits + " scaffold reads=" + scaffold.Reads);
            }
            finally
            {
                NetConstructionOrders.Reset(); NetConstructionOrders.Active = active; NetConstructionOrders.GuestMode = guest;
                city.Buildings.Visits = 0;
            }
            check("Structure refresh: claimed building beyond a large unclaimed city prefix stays addressable",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(own.Key), own), "");
            check("Structure refresh: repairing and ruined buildings remain in the native index even outside adapted list",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(repair.Key), repair)
                    && ReferenceEquals(NetStructureOrders.FindOwnedStructure(ruined.Key), ruined), "");
            check("Structure refresh: construction and headquarters outside ordinary ownership list remain addressable",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(scaffold.Key), scaffold)
                    && ReferenceEquals(NetStructureOrders.FindOwnedStructure(home.Key), home), "");
            check("Structure refresh: standalone Gates collections remain included and unclaimed city stays excluded",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(gate.Key), gate)
                    && NetStructureOrders.FindOwnedStructure("123") == null, "");
            check("Structure refresh: periodic candidates do not enumerate the unclaimed city when native index is available",
                city.Buildings.Visits == 0, "full city visits=" + city.Buildings.Visits);

            city.Buildings.Visits = 0;
            int baseline = Count(NetStructureOrders.Baseline());
            check("Structure refresh: baseline retains all six live owned structures and ignores missing or malformed owner keys",
                baseline == 6, "states=" + baseline);
            check("Structure refresh: ordinary baseline lookup does not scan the whole city",
                city.Buildings.Visits == 0, "full city visits=" + city.Buildings.Visits);
            city.Buildings.Visits = 0; int stream = 0;
            foreach (NetMessage message in NetStructureOrders.BaselineStream())
                if (message != null) stream += new NetReader(message.Payload).U16();
            check("Structure refresh: streamed baseline keeps native repair/ruin/construction/HQ coverage without eager city scan",
                stream == 6 && city.Buildings.Visits == 0, "states=" + stream + " city visits=" + city.Buildings.Visits);
            var broadcasts = new List<NetMessage>(); city.Buildings.Visits = 0;
            UnityEngine.Time.unscaledTime += 1f; NetStructureOrders.Tick(0.25f, message => broadcasts.Add(message));
            check("Structure refresh: ordinary host broadcast uses the indexed candidate path without suppressing any states",
                Count(broadcasts) == 6 && city.Buildings.Visits == 0, "states=" + Count(broadcasts) + " city visits=" + city.Buildings.Visits);

            broadcasts.Clear();
            foreach (float frame in new[] { .087f, .094f, .095f, .099f, .086f, .052f })
            {
                repair.Health.Hp -= 1;
                UnityEngine.Time.unscaledTime += frame;
                NetStructureOrders.Tick(frame, broadcasts.Add);
            }
            check("Structure refresh: two HP changes reach the wire in 513 ms of uneven frames",
                Count(broadcasts) == 2, "states=" + Count(broadcasts));
            broadcasts.Clear();
            repair.Health.Hp -= 1; NetStructureOrders.Tick(1.97f, broadcasts.Add);
            repair.Health.Hp -= 1; NetStructureOrders.Tick(.03f, broadcasts.Add);
            check("Structure refresh: a long hitch sends the current HP once without replaying missed scans",
                Count(broadcasts) == 1, "states=" + Count(broadcasts));

            var added = new Body("50006"); city.Add(50006, added); NetCoop.BindStructure(added, "p2");
            NetStructureOrders.StructureCreated(added.Key);
            check("Structure refresh: newly claimed native building enters immediately after creation notification",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(added.Key), added), "");
            city.Remove(50006); NetStructureOrders.StructureRemoved(added.Key);
            check("Structure refresh: destroyed native building leaves candidates immediately",
                NetStructureOrders.FindOwnedStructure(added.Key) == null, "");
            var replacement = new Body(added.Key); city.Add(50006, replacement); NetStructureOrders.StructureCreated(added.Key);
            check("Structure refresh: same-id recreation resolves new native identity rather than a retired object",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(added.Key), replacement), "");
            UnityEngine.Object.Destroy(replacement); UnityEngine.Time.unscaledTime += 1f;
            check("Structure refresh: destroyed Unity objects retained in a native controller cannot become candidates",
                NetStructureOrders.FindOwnedStructure(added.Key) == null, "");

            var hostPacket = NetStructureOrders.Baseline();
            var replica = new Body(own.Key); replica.Health.Hp = 7f; city.Index[50001] = replica;
            city.Buildings.Values.Remove(own); city.Buildings.Values.Add(replica);
            NetStructureOrders.Reset(); NetStructureOrders.GuestMode = () => true;
            foreach (NetMessage message in hostPacket) NetStructureOrders.Receive(message);
            NetStructureOrders.ApplyPending();
            check("Structure refresh: guest pending state resolves indexed native replica and applies host health",
                replica.Health.Hp == 53f, "replica hp=" + replica.Health.Hp);
            NetStructureOrders.Reset(); var nextRoom = new Body(own.Key);
            var nextCity = new NativeBuildings(); nextCity.Add(50001, nextRoom); SetScene(nextCity, null);
            check("Structure refresh: room reset and new controller discard previous native references",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(own.Key), nextRoom), "");
            NetCoop.ImportStructureOwners(new Dictionary<string, string>()); UnityEngine.Time.unscaledTime += 1f;
            check("Structure refresh: removed ownership cannot survive the next candidate refresh",
                NetStructureOrders.FindOwnedStructure(own.Key) == null, "");
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { own.Key, "p3" } }); UnityEngine.Time.unscaledTime += 1f;
            check("Structure refresh: imported replacement owner appears without stale ownership-key caching",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(own.Key), nextRoom) && NetCoop.OwnerOfStructure(nextRoom) == "p3", "");
            var legacyBody = new Body("legacy-nonnumeric"); var legacy = new LegacyBuildings(); legacy.Buildings.Add(legacyBody);
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { legacyBody.Key, "p1" } });
            SetScene(legacy, null); NetStructureOrders.Reset();
            check("Structure refresh: supported controller without a native ID dictionary retains enumeration fallback",
                ReferenceEquals(NetStructureOrders.FindOwnedStructure(legacyBody.Key), legacyBody) && Count(NetStructureOrders.Baseline()) == 1, "");

            Measure(check);
            BaselinePacing(check);
        }
        finally
        {
            NetStructureOrders.Reset(); foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            NetBases.Import(homes); NetCoop.ImportStructureOwners(owners); UnityEngine.Time.unscaledTime = beforeTime;
            if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = scenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
        }
    }
    private static int Count(List<NetMessage> packets)
    { int count = 0; foreach (NetMessage message in packets) count += new NetReader(message.Payload).U16(); return count; }
    private static NativeBuildings MakeCity(int count)
    { var city = new NativeBuildings(); for (int i = 1; i <= count; i++) city.Add(i, new Body(i.ToString(CultureInfo.InvariantCulture))); return city; }
    private static void SetScene(object city, GateController gates)
    {
        var scene = new Zenject.SceneContext();
        scene.Container.Values[typeof(Gameplay.ObjectOnMap.PlaceableObjectsController)] = new NativeRouter
            { BuildingsController = city, GatesController = gates };
        UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
        GameBridge.ClearResolveCache();
    }
    private static void Measure(Action<string, bool, string> check)
    {
        NetStructureOrders.GuestMode = () => false; NetBases.Reset();
        var samples = new long[2]; var visits = new int[2]; var bytes = new long[2];
        int[] sizes = { 1000, 30000 };
        for (int scale = 0; scale < sizes.Length; scale++)
        {
            NativeBuildings city = MakeCity(sizes[scale]); var own = new Body("90001"); city.Add(90001, own);
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { own.Key, "p1" } }); SetScene(city, null);
            NetStructureOrders.Reset(); NetStructureOrders.FindOwnedStructure(own.Key); city.Buildings.Visits = 0;
            long allocated = GC.GetAllocatedBytesForCurrentThread(); long begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < 16; i++)
            { UnityEngine.Time.unscaledTime += 1f; NetStructureOrders.FindOwnedStructure(own.Key); }
            samples[scale] = Stopwatch.GetTimestamp() - begin; bytes[scale] = GC.GetAllocatedBytesForCurrentThread() - allocated; visits[scale] = city.Buildings.Visits;
        }
        string details = "16 refreshes; 1000 city ms=" + Ms(samples[0]) + " bytes=" + bytes[0] + " visits=" + visits[0]
            + "; 30000 city ms=" + Ms(samples[1]) + " bytes=" + bytes[1] + " visits=" + visits[1];
        check("Structure refresh scale: fixed owned population has no city-size-proportional periodic scan",
            visits[0] == 0 && visits[1] == 0, details);
        check("Structure refresh scale: fixed owned population has bounded refresh allocations independent of city size",
            bytes[1] <= bytes[0] * 2 + 65536, details);
    }
    private static string Ms(long ticks) { return (ticks * 1000d / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture); }
    private static void BaselinePacing(Action<string, bool, string> check)
    {
        NativeBuildings city = MakeCity(4097); var owners = new Dictionary<string, string>();
        foreach (Body body in city.Buildings.Values) owners.Add(body.Key, "p1");
        NetBases.Reset(); NetCoop.ImportStructureOwners(owners); SetScene(city, null);
        NetStructureOrders.Reset(); NetStructureOrders.Snapshot = null;
        bool yielded; using (var source = NetStructureOrders.BaselineStream().GetEnumerator())
            yielded = source.MoveNext() && source.Current == null;
        int reads = 0; foreach (Body body in city.Buildings.Values) reads += body.Reads;
        check("Structure refresh pacing: native indexed baseline yields before resolving the whole owned city",
            yielded && reads <= 256, "yielded=" + yielded + " identity reads before first yield=" + reads);
        var snapshot = new List<object>();
        foreach (Body body in city.Buildings.Values) { body.Reads = 0; snapshot.Add(body); }
        NetStructureOrders.Snapshot = () => snapshot; NetCoop.ImportStructureOwners(new Dictionary<string, string>());
        NetStructureOrders.Reset();
        using (var source = NetStructureOrders.BaselineStream().GetEnumerator()) yielded = source.MoveNext() && source.Current == null;
        reads = 0; foreach (Body body in city.Buildings.Values) reads += body.Reads;
        check("Structure refresh pacing: legacy snapshot ownership filtering remains paced at the baseline boundary",
            yielded && reads <= 128, "yielded=" + yielded + " identity reads before first yield=" + reads);
    }
}
