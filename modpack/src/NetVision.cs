using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Recipient scouting and local rendering, separate from the host's simulation visibility.</summary>
    public static class NetVision
    {
        private const string HarmonyId = "ifz.modpack.vision";
        private const float SensorCellMeters = 128f;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private sealed class Sensor
        {
            public WeakReference Eye, Source;
            public bool Character;
            public Vector3 Position;
            public string Owner;
            public int CellX, CellZ;
            public bool Indexed;
            public float Radius;
        }
        private struct SightGroup
        {
            public string Id, Owner;
            public int Handle;
            public float X, Z;
        }
        private sealed class View
        {
            public string HostId;
            public bool PointerHidden, VehicleHidden;
            public object Pointer, Vehicle;
            public readonly Dictionary<object, WeakReference> HiddenModels = new Dictionary<object, WeakReference>();
            public HashSet<object> VisibleMembers;
            public bool? Visible;
            public bool MembersDirty = true;
            public object Members;
            public int MemberCount = -1;
            public EventInfo CountEvent, SwapEvent;
            public Action<int> CountChanged;
            public Action Swapped;
            public void InvalidateMembers(int count) { MembersDirty = true; }
            public void InvalidateMembers() { MembersDirty = true; }
        }
        private sealed class IconView { public object Structure; public string Key; public bool Hidden; }
        private sealed class Peer
        {
            public NetSession Session;
            public readonly NetPower.Projection Power = new NetPower.Projection();
            public readonly HashSet<string> UnitDefinitions = new HashSet<string>(StringComparer.Ordinal);
            public int Revision;
            public HashSet<string> Groups = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string[]> SentGroups = new Dictionary<string, string[]>(StringComparer.Ordinal);
            public HashSet<string> VisibleScratch = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<int> MovementScratch = new HashSet<int>();
            public readonly HashSet<string> NewlyVisible = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> NewlyVisibleBuildings = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> RosterKeys = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> VisibleBuildings = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> BuildingScratch = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> Structures = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<int> Movement = new HashSet<int>();
            public readonly HashSet<int> PendingGoneMovement = new HashSet<int>();
            public readonly HashSet<string> Characters = new HashSet<string>(StringComparer.Ordinal);
            public int LastMovementTick = -1;
            public readonly Dictionary<string, HashSet<string>> Waves = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            public readonly Dictionary<string, Vector3> Buildings = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        }
        private static ConditionalWeakTable<object, Sensor> _sensors = new ConditionalWeakTable<object, Sensor>();
        private static ConditionalWeakTable<object, View> _views = new ConditionalWeakTable<object, View>();
        private static readonly List<Sensor> Sensors = new List<Sensor>();
        private static readonly Dictionary<string, Dictionary<long, List<Sensor>>> SensorCells =
            new Dictionary<string, Dictionary<long, List<Sensor>>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> MaxSensorRadius = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly List<WeakReference> Groups = new List<WeakReference>();
        private static readonly List<WeakReference> Icons = new List<WeakReference>();
        private static readonly List<SightGroup> SightGroupsScratch = new List<SightGroup>();
        private static readonly HashSet<object> SightReferencesScratch =
            new HashSet<object>(NetEconomy.ReferenceComparer.Instance);
        private static readonly HashSet<string> ConnectedOwnersScratch = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> LeftOwnersScratch = new List<string>();
        private static ConditionalWeakTable<object, IconView> _iconViews = new ConditionalWeakTable<object, IconView>();
        private static readonly Dictionary<string, Peer> Peers = new Dictionary<string, Peer>(StringComparer.Ordinal);
        private static Func<string> _observer;
        private static Func<bool> _active, _hosting;
        private static Type _groupType, _characterType, _finderObserver;
        private static MethodInfo _finderAdd, _fogAdd;
        private static HashSet<string> _remote;
        private static int _remoteRevision;
        private static bool _live, _rendering, _resetting;
        private static float _clock;
        private static Dictionary<string, StructurePosition> _structureCache = new Dictionary<string, StructurePosition>(StringComparer.Ordinal);
        private static IReadOnlyList<WorldBuilding> _placeables;
        private static readonly HashSet<string> RemoteStructures = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> HiddenStructures = new HashSet<string>(StringComparer.Ordinal);
        private static int _structureOwnerRevision = -1, _structureBaseRevision = -1;
        public static Action<NetSession, HashSet<string>> SendRevealBaseline;
        public static Action<NetSession, HashSet<string>> SendRevealStructuresBaseline;

        public static bool Active { get { return Live(); } }

        public static int Apply(Func<string> observer, Func<bool> active, Func<bool> hosting)
        {
            RemoveAll();
            _observer = observer; _active = active; _hosting = hosting;
            _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
            _characterType = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            Type eye = ReflectionUtil.FindType("Gameplay.FogOfWar.FogOfWarObserver");
            Type finder = ReflectionUtil.FindType("Gameplay.FogOfWar.FogOfWarObserversCountFinder");
            Type fog = ReflectionUtil.FindType("Gameplay.FogOfWar.FogOfWarUnitsVoid");
            _finderObserver = finder == null ? null : finder.GetNestedType("Observer");
            _finderAdd = finder == null || _finderObserver == null ? null
                : finder.GetMethod("Add", new[] { _finderObserver });
            _fogAdd = fog == null ? null : fog.GetMethod("Add", new[] { typeof(Vector3), typeof(float) });
            if (_finderAdd == null || _fogAdd == null || eye == null)
            {
                ModPackLog.Warn("recipient scouting unavailable: native fog contract incomplete");
                RemoveAll(); return 0;
            }
            int count = 0;
            count += Hook(eye, "CustomUpdate", "ObserverPrefix", true);
            count += Hook(_groupType, "CustomUpdate", "GroupPostfix", false);
            count += Hook(_groupType, "Show", "GroupShownPostfix", false);
            count += Hook(_characterType, "EnableObjectAndRenderer", "CharacterPostfix", false);
            Type view = ReflectionUtil.FindType("Gameplay.Units.Views.CharacterView");
            count += Hook(view, "EnableRenderer", "RendererPrefix", true);
            foreach (string type in new[] { "Gameplay.Units.Icons.Pointer", "Gameplay.Units.Icons.HumanPointer" })
            {
                Type pointer = ReflectionUtil.FindType(type);
                count += Hook(pointer, "Show", "PointerPostfix", false);
                count += Hook(pointer, "ShowImmediately", "PointerPostfix", false);
            }
            count += Hook(ReflectionUtil.FindType("Gameplay.Vehicles.Vehicle"), "Show", "VehiclePostfix", false);
            count += Hook(ReflectionUtil.FindType("UI.MapIcons.StructureIcon"), "RefreshState", "IconPostfix", false);
            return count;
        }

        private static int Hook(Type type, string name, string callback, bool prefix)
        {
            MethodInfo method = type == null ? null : type.GetMethod(name, Instance | BindingFlags.DeclaredOnly);
            if (method == null) return 0;
            var patch = new HarmonyMethod(typeof(NetVision).GetMethod(callback));
            Harmony.Patch(method, prefix ? patch : null, prefix ? null : patch);
            return 1;
        }

        private static bool Live()
        {
            if (_resetting) return false;
            bool live = _active != null && _active() && _observer != null && !string.IsNullOrEmpty(_observer());
            if (live) _live = true;
            return live;
        }

        private static bool Hosting()
        { return _hosting != null && _hosting(); }

        internal static bool Shared(string observer, string owner)
        { return !string.IsNullOrEmpty(observer) && !string.IsNullOrEmpty(owner)
            && (observer == owner || NetPact.AreAllied(observer, owner)); }

        // Not readonly: the regression harness restores static readonly collections by
        // Clear()/Add(), which a raw array refuses.
        private static Type[] TypeArgument = { typeof(Type) };
        private static Type[] BoolArgument = { typeof(bool) };

        private static object Parent(object component, Type type)
        {
            if (component == null || type == null) return null;
            MethodInfo get = GameBridge.MethodWith(component.GetType(), "GetComponentInParent", TypeArgument);
            return get == null ? null : get.Invoke(component, new object[] { type });
        }

        private static string Owner(Sensor sensor)
        {
            object source = sensor.Source == null ? null : sensor.Source.Target;
            if (!GameBridge.Alive(source)) return null;
            return sensor.Character
                ? GameBridge.IsPlayer(source) ? NetPopulation.OwnerOf(source) : null
                : NetCoop.OwnerOfGroup(source);
        }

        private static int Cell(float value) { return (int)Math.Floor(value / SensorCellMeters); }
        // Mono XORs the halves of Int64 for hashing; raw (x,x) would always hash to zero.
        // Odd multiplication permutes all 32 bits of x while keeping the cell key unique.
        private static long CellKey(int x, int z) { return unchecked(((long)((uint)x * 0x9E3779B1u) << 32) ^ (uint)z); }

        private static void IndexSensor(Sensor sensor, string owner, Vector3 position, float radius)
        {
            int x = Cell(position.x), z = Cell(position.z);
            if (sensor.Indexed && (sensor.Owner != owner || sensor.CellX != x || sensor.CellZ != z))
                RemoveSensor(sensor);
            string priorOwner = sensor.Owner; float priorRadius = sensor.Radius;
            sensor.Owner = owner; sensor.Position = position; sensor.Radius = Math.Max(0f, Math.Min(4000f, radius));
            if (string.IsNullOrEmpty(owner)) return;
            Dictionary<long, List<Sensor>> cells;
            if (!SensorCells.TryGetValue(owner, out cells))
            { cells = new Dictionary<long, List<Sensor>>(); SensorCells.Add(owner, cells); }
            if (!sensor.Indexed)
            {
                long key = CellKey(x, z); List<Sensor> bucket;
                if (!cells.TryGetValue(key, out bucket)) { bucket = new List<Sensor>(); cells.Add(key, bucket); }
                bucket.Add(sensor); sensor.CellX = x; sensor.CellZ = z; sensor.Indexed = true;
            }
            float max;
            if (priorOwner == owner && MaxSensorRadius.TryGetValue(owner, out max) && priorRadius >= max && sensor.Radius < priorRadius)
                RecomputeMaxRadius(owner);
            if (!MaxSensorRadius.TryGetValue(owner, out max) || sensor.Radius > max)
                MaxSensorRadius[owner] = sensor.Radius;
        }

        private static void RemoveSensor(Sensor sensor)
        {
            if (!sensor.Indexed || string.IsNullOrEmpty(sensor.Owner)) return;
            string owner = sensor.Owner; float radius = sensor.Radius;
            Dictionary<long, List<Sensor>> cells; List<Sensor> bucket;
            if (SensorCells.TryGetValue(owner, out cells)
                && cells.TryGetValue(CellKey(sensor.CellX, sensor.CellZ), out bucket))
            {
                bucket.Remove(sensor);
                if (bucket.Count == 0) cells.Remove(CellKey(sensor.CellX, sensor.CellZ));
                if (cells.Count == 0) SensorCells.Remove(owner);
            }
            sensor.Indexed = false;
            float max;
            if (MaxSensorRadius.TryGetValue(owner, out max) && radius >= max) RecomputeMaxRadius(owner);
        }

        private static void RecomputeMaxRadius(string owner)
        {
            float max = 0f; Dictionary<long, List<Sensor>> cells;
            if (SensorCells.TryGetValue(owner, out cells))
                foreach (List<Sensor> bucket in cells.Values)
                    foreach (Sensor sensor in bucket) if (sensor.Radius > max) max = sensor.Radius;
            if (max <= 0f) MaxSensorRadius.Remove(owner); else MaxSensorRadius[owner] = max;
        }

        public static bool ObserverPrefix(object __instance, Vector3 __0)
        {
            if (!Live()) return true;
            Sensor sensor;
            if (!_sensors.TryGetValue(__instance, out sensor))
            {
                object source = Parent(__instance, _groupType);
                bool character = source == null;
                if (source == null) source = Parent(__instance, _characterType);
                sensor = new Sensor { Eye = new WeakReference(__instance),
                    Source = new WeakReference(source), Character = character };
                _sensors.Add(__instance, sensor); Sensors.Add(sensor);
            }
            __0.y = 0f;
            float radius = Convert.ToSingle(GameBridge.Member(__instance, "Radius") ?? 0f);
            IndexSensor(sensor, Owner(sensor), __0, radius);
            bool local = Shared(_observer(), sensor.Owner);
            // AI and native spawn conversion must still see every colony on the host.
            if (Hosting() || local)
            {
                object observer = Activator.CreateInstance(_finderObserver);
                _finderObserver.GetField("Position").SetValue(observer, __0);
                _finderObserver.GetField("Radius").SetValue(observer, radius);
                _finderAdd.Invoke(GameBridge.Member(__instance, "_fogOfWarObserversCountFinder"), new[] { observer });
            }
            if (local)
                _fogAdd.Invoke(GameBridge.Member(__instance, "_fogOfWarUnitsVoid"), new object[] { __0, radius });
            return false;
        }

        public static bool CanSee(string observer, float x, float z)
        {
            if (!Live()) return true;
            if (string.IsNullOrEmpty(observer) || !Finite(x) || !Finite(z)) return false;
            foreach (var owner in SensorCells)
            {
                if (!Shared(observer, owner.Key)) continue;
                float maxRadius;
                if (!MaxSensorRadius.TryGetValue(owner.Key, out maxRadius) || maxRadius <= 0f) continue;
                // Any observer passing the strict circle check lies within these closed
                // bounds. Keep the original x/z visit order and exact test at cell edges.
                int firstX = Cell(x - maxRadius), lastX = Cell(x + maxRadius);
                int firstZ = Cell(z - maxRadius), lastZ = Cell(z + maxRadius);
                Dictionary<long, List<Sensor>> ownerCells = owner.Value;
                for (int cx = firstX; cx <= lastX; cx++)
                    for (int cz = firstZ; cz <= lastZ; cz++)
                    {
                        List<Sensor> bucket;
                        if (!ownerCells.TryGetValue(CellKey(cx, cz), out bucket)) continue;
                        for (int i = bucket.Count - 1; i >= 0; i--)
                        {
                            Sensor sensor = bucket[i];
                            float dx = sensor.Position.x - x, dz = sensor.Position.z - z;
                            // Cells include many observers outside the exact circle. Only matching
                            // circles need live Unity state; never cache detection across queries.
                            if (!(sensor.Radius > 0f && dx * dx + dz * dz < sensor.Radius * sensor.Radius)) continue;
                            object eye = sensor.Eye.Target;
                            if (!GameBridge.Alive(eye) || !GameBridge.Alive(sensor.Source.Target)) continue;
                            if (GameBridge.Member(eye, "DetectionEnabled") is bool enabled && enabled) return true;
                        }
                    }
            }
            return false;
        }

        private static bool Finite(float value)
        { return !float.IsNaN(value) && !float.IsInfinity(value); }

        private static View Observe(object group)
        {
            View view;
            if (!_views.TryGetValue(group, out view))
            {
                view = new View(); _views.Add(group, view); Groups.Add(new WeakReference(group));
                view.CountEvent = group.GetType().GetEvent("CharactersNumberChanged", Instance);
                view.SwapEvent = group.GetType().GetEvent("OnCharactersSwaped", Instance);
                if (view.CountEvent != null && view.CountEvent.EventHandlerType == typeof(Action<int>))
                { view.CountChanged = view.InvalidateMembers; view.CountEvent.AddEventHandler(group, view.CountChanged); }
                if (view.SwapEvent != null && view.SwapEvent.EventHandlerType == typeof(Action))
                { view.Swapped = view.InvalidateMembers; view.SwapEvent.AddEventHandler(group, view.Swapped); }
            }
            return view;
        }

        private static void Unwatch(object group, View view)
        {
            if (view.CountChanged != null) view.CountEvent.RemoveEventHandler(group, view.CountChanged);
            if (view.Swapped != null) view.SwapEvent.RemoveEventHandler(group, view.Swapped);
            view.CountChanged = null; view.Swapped = null;
        }

        public static void NoteGroup(string hostId, object group)
        {
            if (!Live() || !GameBridge.Alive(group)) return;
            Observe(group).HostId = hostId;
            PresentGroup(group);
        }

        internal static void NoteMembers(object group, string[] projected)
        {
            if (!Live() || Hosting()) return;
            View view = Observe(group);
            if (projected == null && view.VisibleMembers == null) return;
            if (projected == null) view.VisibleMembers = null;
            else
            {
                if (view.VisibleMembers == null) view.VisibleMembers = new HashSet<object>(NetEconomy.ReferenceComparer.Instance);
                view.VisibleMembers.Clear();
                foreach (string id in projected)
                {
                    object person = NetGroups.FindCharacter(id) ?? NetUnits.Find(id);
                    if (person != null) view.VisibleMembers.Add(person);
                }
            }
            view.MembersDirty = true;
            PresentGroup(group);
        }

        internal static bool MemberVisible(object group, object person)
        {
            View view;
            return !Live() || (Visible(group) && (!_views.TryGetValue(group, out view)
                || view.VisibleMembers == null || view.VisibleMembers.Contains(person)));
        }

        public static void ForgetGroup(object group)
        {
            if (group == null) return;
            View view;
            if (_views.TryGetValue(group, out view)) { Unwatch(group, view); _views.Remove(group); }
            Groups.RemoveAll(reference => ReferenceEquals(reference.Target, group) || !GameBridge.Alive(reference.Target));
        }

        public static bool Visible(object group)
        {
            if (!Live()) return true;
            if (!GameBridge.Alive(group)) return false;
            string owner = NetCoop.OwnerOfGroup(group), observer = _observer();
            if (Shared(observer, owner)) return true;
            if (!Hosting() && _remote != null)
            {
                View view;
                string id = _views.TryGetValue(group, out view) ? view.HostId : null;
                if (string.IsNullOrEmpty(id)) id = GameBridge.Member(group, "Id") as string;
                return !string.IsNullOrEmpty(id) && _remote.Contains(id);
            }
            object p = GameBridge.Member(group, "Position");
            return p is Vector3 && CanSee(observer, ((Vector3)p).x, ((Vector3)p).z);
        }

        public static bool VisibleGroupFor(string owner, GroupState group)
        { return group != null && (Shared(owner, group.Owner) || CanSee(owner, group.X, group.Z)); }

        public static bool VisibleCharacterFor(string owner, UnitState person)
        { return person != null && (Shared(owner, person.Owner) || CanSee(owner, person.X, person.Z)); }

        public static bool VisibleBuilding(string owner, WorldBuilding building, HashSet<string> newlyVisible)
        {
            return building != null && (Shared(owner, NetCoop.StructureOwner(building.Key))
                || CanSee(owner, building.X, building.Z));
        }

        public static bool VisibleAdoptedBuilding(string owner, BuildingOp building, HashSet<string> newlyVisible)
        {
            if (building == null) return false;
            if (Shared(owner, NetCoop.StructureOwner(building.Key))) return true;
            return CanSeeStructure(owner, building.Key);
        }

        public static void NoteBuilding(string owner, string key, Vector3 position)
        { if (!string.IsNullOrEmpty(owner) && !string.IsNullOrEmpty(key)) For(owner).Buildings[key] = position; }

        public static bool VisibleGroupForWave(string owner, WaveGroup group)
        { return group != null && CanSee(owner, group.X, group.Z); }

        public static WaveState WaveFor(string owner, WaveState wave)
        {
            if (wave == null) return null;
            Peer peer = For(owner);
            HashSet<string> old;
            peer.Waves.TryGetValue(wave.Id ?? "", out old);
            var visible = new WaveState { Id = wave.Id, Partial = true };
            var current = new HashSet<string>(StringComparer.Ordinal);
            foreach (WaveGroup group in wave.Groups) if (!string.IsNullOrEmpty(group.HostGroupId)) current.Add(group.HostGroupId);
            foreach (WaveGroup group in wave.Groups)
                if (CanSee(owner, group.X, group.Z)) visible.Groups.Add(group);
            if (old != null)
            {
                if (wave.Partial)
                { foreach (string id in wave.Retired) if (old.Contains(id)) visible.Retired.Add(id); }
                else foreach (string id in old) if (!current.Contains(id)) visible.Retired.Add(id);
            }
            // Projection is side-effect free. Only the final transport filter commits
            // membership, so a preselected reveal cannot turn an omitted live group into a death.
            return visible.Groups.Count == 0 && visible.Retired.Count == 0 ? null : visible;
        }

        public static WaveState WaveForGroups(WaveState wave, HashSet<string> ids)
        {
            if (wave == null) return null;
            var visible = new WaveState { Id = wave.Id, Partial = true };
            foreach (WaveGroup group in wave.Groups)
                if (ids != null && ids.Contains(group.HostGroupId)) visible.Groups.Add(group);
            return visible.Groups.Count == 0 ? null : visible;
        }

        public static NetMessage SnapshotFor(string owner, NetDelta delta)
        {
            Peer peer = For(owner);
            NetMessage source = delta.BuildSnapshot();
            var r = new NetReader(source.Payload); int tick = r.I32(), count = (int)r.Var();
            var kept = new List<UnitSample>();
            for (int i = 0; i < count; i++)
            {
                var unit = new UnitSample { Id = r.I32(), Kind = r.U8(), X = NetFixed.ToMeters(r.I32()),
                    Z = NetFixed.ToMeters(r.I32()), Count = r.U8() };
                if (Shared(owner, NetCoop.OwnerOfSquad(unit.Id)) || CanSee(owner, unit.X, unit.Z))
                { kept.Add(unit); peer.Movement.Add(unit.Id); }
            }
            peer.LastMovementTick = Math.Max(tick, peer.LastMovementTick);
            var w = new NetWriter().I32(peer.LastMovementTick).Var((uint)kept.Count);
            foreach (UnitSample unit in kept) w.I32(unit.Id).U8(unit.Kind).I32(NetFixed.FromMeters(unit.X))
                .I32(NetFixed.FromMeters(unit.Z)).U8(unit.Count);
            return new NetMessage(NetMsg.Snapshot, w.Build());
        }

        public static NetMessage RevealMovement(string owner, List<GroupState> groups)
        {
            if (string.IsNullOrEmpty(owner) || groups == null) return null;
            Peer peer = For(owner);
            // CollectSelected already captured the positions and roster for this reveal.
            // A second scan of the whole map can disagree with the group packet just sent.
            var visible = new List<UnitSample>();
            foreach (GroupState group in groups)
            {
                if (group == null || group.Handle <= 0 || group.Members <= 0 || string.IsNullOrEmpty(group.Id)) continue;
                if (!Shared(owner, group.Owner) && (!CanSee(owner, group.X, group.Z) || !HasVisibleMember(owner, group.Id))) continue;
                visible.Add(new UnitSample { Id = group.Handle, Kind = (byte)(string.IsNullOrEmpty(group.Owner) ? 1 : 0),
                    X = group.X, Z = group.Z, Count = (byte)Math.Min(byte.MaxValue, group.Members) });
            }
            if (visible.Count == 0) return null;
            if (peer.LastMovementTick == int.MaxValue) throw new InvalidOperationException("movement tick exhausted");
            int tick = peer.LastMovementTick + 1;
            var writer = new NetWriter().I32(tick).Var((uint)visible.Count);
            foreach (UnitSample unit in visible)
                writer.I32(unit.Id).U8(unit.Kind).I32(NetFixed.FromMeters(unit.X))
                    .I32(NetFixed.FromMeters(unit.Z)).U8(unit.Count);
            writer.Var(0);
            return new NetMessage(NetMsg.Delta, writer.Build());
        }

        public static void CollectMovementRevocations(List<NetSession> sessions)
        {
            if (sessions == null) return;
            foreach (NetSession session in sessions)
            {
                string owner = NetRoom.OwnerOf(session);
                NetMessage revoke = TakeMovementRevocations(owner);
                if (revoke != null) session.SendTo(revoke);
            }
        }

        private static bool NativeVisible(object group)
        {
            MethodInfo visible = GameBridge.MethodNoArgs(group.GetType(), "IsVisible");
            return visible == null || object.Equals(visible.Invoke(group, null), true);
        }

        public static void GroupPostfix(object __instance)
        {
            if (Live()) Observe(__instance);
        }

        public static void GroupShownPostfix(object __instance)
        {
            if (!Live() || _rendering) return;
            Observe(__instance).MembersDirty = true;
            PresentGroup(__instance);
        }

        private static void Invoke(object target, string name)
        {
            MethodInfo method = target == null ? null : GameBridge.MethodNoArgs(target.GetType(), name);
            if (method != null) method.Invoke(target, null);
        }

        private static bool PartActive(object part)
        { return object.Equals(GameBridge.Member(GameBridge.Member(part, "gameObject"), "activeSelf"), true); }

        private static void SetPart(object part, bool active)
        {
            object go = GameBridge.Member(part, "gameObject");
            MethodInfo set = go == null ? null : GameBridge.MethodWith(go.GetType(), "SetActive", BoolArgument);
            if (set != null) set.Invoke(go, new object[] { active });
        }

        public static void PresentGroup(object group)
        {
            if (!GameBridge.Alive(group) || _rendering) return;
            View view = Observe(group);
            bool visible = Visible(group);
            IList members = GameBridge.Member(group, "Characters") as IList;
            int count = members == null ? -1 : members.Count;
            bool changed = view.Visible != visible;
            bool refreshMembers = view.MembersDirty || !ReferenceEquals(view.Members, members) || view.MemberCount != count;
            if (!changed && !refreshMembers) return;
            view.Members = members; view.MemberCount = count; view.MembersDirty = false;
            _rendering = true;
            try
            {
                object pointer = GameBridge.Member(group, "Pointer");
                if (!visible && GameBridge.Alive(pointer))
                {
                    view.Pointer = pointer; view.PointerHidden = true;
                    Invoke(pointer, "HideImmediately");
                }
                else if (view.PointerHidden)
                {
                    if (NativeVisible(group) && ReferenceEquals(pointer, view.Pointer)) Invoke(pointer, "ShowImmediately");
                    view.PointerHidden = false; view.Pointer = null;
                }
                if (visible)
                {
                    if (NativeVisible(group)) RestoreModels(view);
                    view.HiddenModels.Clear();
                }
                if ((!visible || view.VisibleMembers != null) && members != null)
                    foreach (object person in members)
                    {
                        if (visible && view.VisibleMembers.Contains(person)) continue;
                        object model = GameBridge.Member(person, "View");
                        if (GameBridge.Alive(model) && PartActive(model))
                        { view.HiddenModels[model] = new WeakReference(person); SetPart(model, false); }
                    }
                object vehicle = GameBridge.Member(GameBridge.Member(group, "VehicleHandler"), "Vehicle");
                if (!visible && GameBridge.Alive(vehicle))
                { view.Vehicle = vehicle; view.VehicleHidden = true; Invoke(vehicle, "Hide"); }
                else if (view.VehicleHidden)
                {
                    if (NativeVisible(group) && ReferenceEquals(vehicle, view.Vehicle)) Invoke(vehicle, "Show");
                    view.Vehicle = null; view.VehicleHidden = false;
                }
            }
            finally { _rendering = false; }
            if (view.Visible != visible)
            {
                view.Visible = visible;
                if (visible && Live()) Invoke(group, "HandleGroupSpotted");
                else NetPlayerView.HiddenPostfix(group);
                NetPlayerView.Invalidate();
            }
        }

        private static void RestoreModels(View view)
        {
            foreach (var entry in view.HiddenModels)
            {
                object person = entry.Value.Target;
                if (!GameBridge.Alive(entry.Key) || !GameBridge.Alive(person)) continue;
                MethodInfo inside = GameBridge.MethodNoArgs(person.GetType(), "IsInsideEnterable");
                if (inside == null || !object.Equals(inside.Invoke(person, null), true)) SetPart(entry.Key, true);
            }
        }

        public static bool RendererPrefix(object __instance)
        {
            if (!Live() || _rendering) return true;
            object person = Parent(__instance, _characterType);
            object group = GameBridge.Member(person, "IGroup");
            if (group == null || MemberVisible(group, person)) return true;
            Observe(group).HiddenModels[__instance] = new WeakReference(person);
            return false;
        }

        public static void CharacterPostfix(object __instance)
        {
            if (!Live()) return;
            NetPerf.Begin();
            object group = GameBridge.Member(__instance, "IGroup");
            if (group == null || MemberVisible(group, __instance)) { NetPerf.End("角色显隐"); return; }
            object model = GameBridge.Member(__instance, "View");
            if (GameBridge.Alive(model))
            { Observe(group).HiddenModels[model] = new WeakReference(__instance); SetPart(model, false); }
            NetPerf.End("角色显隐");
        }

        public static void PointerPostfix(object __instance)
        {
            if (!Live() || _rendering) return;
            object group = GameBridge.Member(__instance, "Group");
            if (group != null && !Visible(group))
            {
                View view = Observe(group); view.Pointer = __instance; view.PointerHidden = true;
                Invoke(__instance, "HideImmediately");
            }
        }

        public static void VehiclePostfix(object __instance)
        {
            if (!Live() || _rendering) return;
            object group = GameBridge.Member(__instance, "Owner");
            if (group != null && !Visible(group))
            {
                View view = Observe(group); view.Vehicle = __instance; view.VehicleHidden = true;
                Invoke(__instance, "Hide");
            }
        }

        public static void IconPostfix(object __instance)
        {
            if (!Live()) return;
            // A zoom or layer change makes the game refresh every icon at once, so this hook
            // is where a frame-sized spike hides. Sample it, and reuse the identity we just
            // read instead of resolving the same structure twice.
            NetPerf.Begin();
            object structure = GameBridge.Member(__instance, "_structure");
            IconView state;
            if (!_iconViews.TryGetValue(__instance, out state))
            {
                state = new IconView(); _iconViews.Add(__instance, state);
                Icons.Add(new WeakReference(__instance));
            }
            state.Structure = structure;
            state.Key = GameBridge.Alive(structure) ? NetHeadquarters.Key(structure) : null;
            state.Hidden = HideIcon(state);
            if (state.Hidden) SetPart(__instance, false);
            NetPerf.End("图标");
        }

        private static bool HideIcon(IconView state)
        {
            if (string.IsNullOrEmpty(state.Key)) return false;
            // IconPostfix already resolved this structure's identity a few lines above, so
            // the sight test takes it instead of asking the native object for it again.
            if (!Hosting())
            {
                if (HiddenStructures.Contains(state.Key)) return true;
                if (RemoteStructures.Contains(state.Key)) return false;
            }
            string owner = NetBases.Find(state.Key)?.Owner ?? NetCoop.IndexedStructureOwner(state.Key);
            return !string.IsNullOrEmpty(owner) && !Shared(_observer(), owner)
                && !StructureInSight(_observer(), state.Structure, state.Key);
        }

        private static void RefreshIconVisibility()
        {
            for (int i = Icons.Count - 1; i >= 0; i--)
            {
                object icon = Icons[i].Target;
                if (!GameBridge.Alive(icon)) { Icons.RemoveAt(i); continue; }
                IconView state;
                if (!_iconViews.TryGetValue(icon, out state) || !GameBridge.Alive(state.Structure)) continue;
                bool hide = HideIcon(state);
                if (state.Hidden == hide) continue;
                state.Hidden = hide;
                if (!hide) { Invoke(icon, "RefreshState"); continue; }
                SetPart(icon, false);
                try
                {
                    NetAssetVision.ClosePanels(GameBridge.Member(state.Structure, "InfoPanelController")
                        ?? GameBridge.Resolve("Controllers.InfoPanelController"), state.Structure, null);
                }
                catch (Exception e) { ModPackLog.Warn("structure panel withdrawal: " + e.GetBaseException().Message); }
            }
        }

        private static Peer For(string owner)
        {
            NetSession session = NetRoom.SessionOf(owner);
            Peer peer;
            if (!Peers.TryGetValue(owner, out peer) || !ReferenceEquals(peer.Session, session))
                Peers[owner] = peer = new Peer { Session = session };
            return peer;
        }

        internal static NetPower.Projection PowerFor(string owner) { return For(owner).Power; }

        internal static void BeginBaseline(string owner)
        {
            if (string.IsNullOrEmpty(owner) || !Live() || !Hosting()) return;
            Peer previous = For(owner);
            // Loading clients discard early world traffic. Rebuild their knowledge,
            // while preserving sequence numbers already consumed on this connection.
            Peers[owner] = new Peer { Session = previous.Session,
                Revision = previous.Revision, LastMovementTick = previous.LastMovementTick };
        }

        public static NetMessage SightFor(string owner, List<GroupState> groups, bool force)
        { return SightFor(owner, groups, null, force); }

        internal static NetMessage InitialSightFor(string owner)
        {
            if (!Live() || string.IsNullOrEmpty(owner)) return null;
            CollectSightGroups(SightGroupsScratch,SightReferencesScratch);
            NetMessage message = SightForSamples(owner,SightGroupsScratch,null,true,trackGroups:true);
            TakeNewlyVisible(owner);
            return message;
        }

        public static NetMessage SightFor(string owner, List<GroupState> groups,
                                          List<UnitSample> movement, bool force)
        {
            if(groups==null)return null;
            var samples=new List<SightGroup>(groups.Count);
            foreach(GroupState group in groups)
                if(group!=null)samples.Add(new SightGroup{Id=group.Id,Owner=group.Owner,X=group.X,Z=group.Z});
            return SightForSamples(owner,samples,movement,force);
        }

        private static NetMessage SightForSamples(string owner,List<SightGroup> groups,
                                                   List<UnitSample> movement,bool force,bool trackGroups = false)
        {
            if (!Live() || string.IsNullOrEmpty(owner)) return null;
            Peer peer = For(owner);
            HashSet<string> visible=peer.VisibleScratch;visible.Clear();
            HashSet<int> visibleMovement = peer.MovementScratch; visibleMovement.Clear();
            foreach (SightGroup group in groups)
                if (!string.IsNullOrEmpty(group.Id) && (Shared(owner, group.Owner)
                    || CanSee(owner, group.X, group.Z) && HasVisibleMember(owner, group.Id)))
                {
                    visible.Add(group.Id);
                    if (trackGroups) visibleMovement.Add(group.Handle);
                }
            if (movement != null)
                foreach (UnitSample unit in movement)
                    if (Shared(owner, NetCoop.OwnerOfSquad(unit.Id)) || CanSee(owner, unit.X, unit.Z))
                        visibleMovement.Add(unit.Id);
            if (trackGroups || movement != null)
            {
                foreach (int id in peer.Movement)
                    if (!visibleMovement.Contains(id)) peer.PendingGoneMovement.Add(id);
            }
            bool changed = force || peer.Revision == 0 || !peer.Groups.SetEquals(visible);
            if (!changed) return null;
            if (visible.Count > 16384 || peer.Revision == int.MaxValue) throw new InvalidOperationException("scouting state limit");
            peer.NewlyVisible.Clear();
            foreach (string id in visible)
                if (force || !peer.Groups.Contains(id)) peer.NewlyVisible.Add(id);
            HashSet<string> previous=peer.Groups;peer.Groups=visible;peer.VisibleScratch=previous;
            var w = new NetWriter().I32(++peer.Revision).U16((ushort)visible.Count);
            foreach (string id in visible) w.Text(id);
            return new NetMessage(NetMsg.SightState, w.Build());
        }

        public static void Receive(NetMessage message)
        {
            if (message == null || message.Type != NetMsg.SightState) return;
            var r = new NetReader(message.Payload);
            int revision = r.I32(), count = r.U16();
            if (revision <= 0 || count > 16384) throw new InvalidOperationException("invalid scouting state");
            var visible = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                string id = r.Text();
                if (id.Length == 0 || id.Length > 256 || !visible.Add(id)) throw new InvalidOperationException("invalid scouting identity");
            }
            if (r.HasMore()) throw new InvalidOperationException("unexpected scouting state data");
            if (revision <= _remoteRevision) return;
            _remoteRevision = revision; _remote = visible;
            foreach (WeakReference reference in Groups)
                if (GameBridge.Alive(reference.Target)) PresentGroup(reference.Target);
            NetPlayerView.Invalidate();
        }

        public static HashSet<string> TakeNewlyVisible(string owner)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            Peer peer;
            if (Peers.TryGetValue(owner ?? "", out peer))
            { result.UnionWith(peer.NewlyVisible); peer.NewlyVisible.Clear(); }
            return result;
        }

        public static HashSet<string> TakeNewlyVisibleBuildings(string owner)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            Peer peer;
            if (Peers.TryGetValue(owner ?? "", out peer))
            { result.UnionWith(peer.NewlyVisibleBuildings); peer.NewlyVisibleBuildings.Clear(); }
            return result;
        }

        public static NetMessage TakeMovementRevocations(string owner)
        {
            Peer peer;
            if (!Peers.TryGetValue(owner ?? "", out peer) || peer.PendingGoneMovement.Count == 0) return null;
            int tick = peer.LastMovementTick == int.MaxValue ? int.MaxValue : peer.LastMovementTick + 1;
            var w = new NetWriter().I32(tick).Var(0).Var((uint)peer.PendingGoneMovement.Count);
            foreach (int id in peer.PendingGoneMovement) w.I32(id);
            peer.PendingGoneMovement.Clear(); peer.LastMovementTick = tick;
            return new NetMessage(NetMsg.Delta, w.Build());
        }

        public static NetMessage FilterFor(string owner, NetMessage message)
        { return FilterFor(owner, message, false); }

        internal static NetMessage FilterFor(string owner, NetMessage message, bool skipEmptyDeltas, UnitBroadcast units = null)
        {
            if (message == null) return null;
            if (message.Type == NetMsg.LootState)
                return !string.IsNullOrEmpty(owner) && message.Recipient == owner ? message : null;
            if (_active == null) return message.Type == NetMsg.PowerState ? null : message;
            if (!ScopedWorldMessage(message.Type) && message.Type != NetMsg.Roster) return message;
            if (string.IsNullOrEmpty(owner)) return null;
            if (!Hosting()) return ScopedWorldMessage(message.Type) ? null : message;
            if (!Live()) return ScopedWorldMessage(message.Type) ? null : message;
            switch (message.Type)
            {
                case NetMsg.Roster:
                    return FilterRoster(owner, message);
                case NetMsg.Groups:
                    return FilterGroups(owner, message, skipEmptyDeltas);
                case NetMsg.Units:
                    return FilterUnits(owner, units ?? new UnitBroadcast(message), skipEmptyDeltas);
                case NetMsg.Combat:
                    Peer known = For(owner);
                    var hits = NetCmd.DecCombat(message.Payload).FindAll(c =>
                        c.Dead && known.Characters.Contains(c.Id) || CharacterVisible(owner, c.Id));
                    return skipEmptyDeltas && hits.Count == 0 ? null : NetCmd.EncCombat(hits);
                case NetMsg.Snapshot:
                case NetMsg.Delta:
                    return FilterMovement(owner, message);
                case NetMsg.Wave:
                    return FilterWave(owner, message);
                case NetMsg.Buildings:
                    return FilterBuildings(owner, message, skipEmptyDeltas);
                case NetMsg.StructureState:
                    Peer state = For(owner);
                    return NetStructureOrders.FilterFor(message, key => CanSeeStructure(owner, key),
                        key => state.Structures.Add(key));
                case NetMsg.PowerState:
                    return NetPower.FilterFor(owner, message, For(owner).Power);
                case NetMsg.AreaWorkState:
                case NetMsg.VehicleState:
                case NetMsg.ConstructionState:
                    return NetAssetVision.FilterFor(owner, message);
                default:
                    return message;
            }
        }

        private static NetMessage FilterRoster(string owner, NetMessage message)
        {
            NetCmd.RoomState source = NetCmd.DecRoster(message.Payload);
            var visible = new NetCmd.RoomState();
            Peer peer = For(owner);
            peer.RosterKeys.Clear();
            foreach (NetPeer seat in source.Seats) visible.Seats.Add(seat);
            visible.Pacts.AddRange(source.Pacts);
            foreach (NetBases.SaveData home in source.Bases)
                if (home.Owner == owner || Shared(owner, home.Owner) || CanSee(owner, home.X, home.Z))
                {
                    visible.Bases.Add(home);
                    peer.RosterKeys.Add(home.Key);
                }
            visible.HasBases = source.HasBases;
            foreach (KeyValuePair<string, string> structure in source.Structures)
                if (Shared(owner, structure.Value) || CanSeeStructure(owner, structure.Key))
                {
                    visible.Structures[structure.Key] = structure.Value;
                    if (StructurePositions().ContainsKey(structure.Key)) peer.RosterKeys.Add(structure.Key);
                }
            visible.HasStructures = source.HasStructures;
            // Relation evaluation uses transitive alliance components and allies' wars.
            // Keep the public graph intact while scoping only asset locations and private invitations.
            visible.Alliances.AddRange(source.Alliances);
            foreach (string offer in source.AllianceOffers)
            {
                string[] pair = (offer ?? "").Split('>');
                if (pair.Length == 2 && (pair[0] == owner || pair[1] == owner)) visible.AllianceOffers.Add(offer);
            }
            visible.HasAlliances = source.HasAlliances;
            return NetCmd.EncRoster(visible);
        }

        internal static void ReceiveStructureRoster(NetCmd.RoomState room)
        {
            if (!Live() || Hosting()) return;
            var current = new HashSet<string>(room.Structures.Keys, StringComparer.Ordinal);
            foreach (NetBases.SaveData home in room.Bases) current.Add(home.Key);
            foreach (string key in RemoteStructures)
            {
                if (current.Contains(key)) continue;
                HiddenStructures.Add(key);
                NetPatches.CancelBuildingRetry(key);
                NetStructureOrders.HideForVision(key);
            }
            HiddenStructures.ExceptWith(current);
            RemoteStructures.Clear(); RemoteStructures.UnionWith(current);
            RefreshIconVisibility();
        }

        private static bool ScopedWorldMessage(byte type)
        {
            return type == NetMsg.Groups || type == NetMsg.Units || type == NetMsg.Combat
                || type == NetMsg.Snapshot || type == NetMsg.Delta || type == NetMsg.Wave
                || type == NetMsg.Buildings || type == NetMsg.StructureState || type == NetMsg.SightState
                || type == NetMsg.AreaWorkState || type == NetMsg.VehicleState
                || type == NetMsg.ConstructionState || type == NetMsg.AssetSight || type == NetMsg.PowerState;
        }

        public static bool CanSeeStructure(string owner, string key)
        {
            if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(key)) return false;
            Vector3 position; string structureOwner;
            return TryStructurePosition(key, out position, out structureOwner)
                && (Shared(owner, structureOwner) || CanSee(owner, position.x, position.z));
        }

        public static HashSet<string> VisibleStructureKeys(string owner)
        {
            var visible = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, StructurePosition> pair in StructurePositions())
                if (Shared(owner, pair.Value.Owner) || CanSee(owner, pair.Value.Position.x, pair.Value.Position.z))
                    visible.Add(pair.Key);
            return visible;
        }

        public static bool NeedsStructureBaseline(string owner, string key)
        {
            Peer state = For(owner);
            return !state.Structures.Contains(key) && CanSeeStructure(owner, key);
        }

        public static void NoteStructure(string owner, string key)
        { if (!string.IsNullOrEmpty(owner) && !string.IsNullOrEmpty(key)) For(owner).Structures.Add(key); }

        private static bool StructureInSight(string owner, object structure)
        { return StructureInSight(owner, structure, NetHeadquarters.Key(structure)); }

        /// <summary>Same test for a caller that already holds the structure's identity.</summary>
        private static bool StructureInSight(string owner, object structure, string key)
        {
            if (!GameBridge.Alive(structure)) return false;
            if (!string.IsNullOrEmpty(key) && CanSeeStructure(owner, key)) return true;
            float x, z;
            return NetPick.PositionOf(structure, out x, out z) && CanSee(owner, x, z);
        }

        private static bool HasVisibleMember(string owner, string groupId)
        {
            string[] ids = NetGroups.HostRoster(groupId);
            if (ids == null || ids.Length == 0) return true;
            foreach (string id in ids) if (CharacterVisible(owner, id)) return true;
            return false;
        }

        private static bool CharacterVisible(string owner, string id)
        {
            object person = NetGroups.HostCharacter(id) ?? NetUnits.Find(id);
            if (!GameBridge.Alive(person)) return false;
            if (Shared(owner, NetCoop.OwnerOfGroup(GameBridge.Member(person, "IGroup")))
                || GameBridge.IsPlayer(person) && Shared(owner, NetPopulation.OwnerOf(person))) return true;
            object p = GameBridge.Member(person, "Position");
            return p is Vector3 && CanSee(owner, ((Vector3)p).x, ((Vector3)p).z);
        }

        internal sealed class UnitBroadcast
        {
            internal readonly NetMessage Source;
            private List<UnitState> _states;
            internal bool Exact { get; private set; }

            internal UnitBroadcast(NetMessage source) { Source = source; }

            internal List<UnitState> Rows()
            {
                if (_states == null)
                {
                    var reader = new NetReader(Source.Payload);
                    _states = NetCmd.ReadUnits(reader);
                    Exact = !reader.HasMore();
                }
                return _states;
            }
        }

        private static NetMessage FilterUnits(string owner, UnitBroadcast units, bool skipEmptyDeltas)
        {
            Peer peer = For(owner);
            List<UnitState> states = units.Rows();
            var visible = new List<UnitState>(states.Count);
            bool hasDefinition = false, changed = !units.Exact;
            for (int i = 0; i < states.Count; i++)
            {
                UnitState person = states[i];
                if (!VisibleCharacterFor(owner, person)) continue;
                if (string.IsNullOrEmpty(person.Id)) { visible.Add(person); continue; }
                if (string.IsNullOrEmpty(person.Info) && !peer.UnitDefinitions.Contains(person.Id))
                {
                    UnitState full = NetUnits.CollectFullById(person.Id);
                    if (full != null && !string.IsNullOrEmpty(full.Info))
                    {
                        full.X = person.X;
                        full.Z = person.Z;
                        full.Owner = person.Owner;
                        full.Soldier = person.Soldier;
                        person = full;
                        changed = true;
                    }
                }
                if (!string.IsNullOrEmpty(person.Info))
                {
                    peer.UnitDefinitions.Add(person.Id);
                    hasDefinition = true;
                }
                peer.Characters.Add(person.Id);
                visible.Add(person);
            }
            if (skipEmptyDeltas && visible.Count == 0) return null;
            NetMessage filtered = !changed && visible.Count == states.Count
                ? new NetMessage(NetMsg.Units, units.Source.Payload) : NetCmd.EncUnits(visible);
            filtered.PreferFast = units.Source.PreferFast && !hasDefinition;
            return filtered;
        }

        private static NetMessage FilterGroups(string owner, NetMessage message, bool skipEmptyDeltas)
        {
            Peer peer = For(owner);
            var visible = new List<GroupState>();
            bool fast = message.PreferFast;
            foreach (GroupState group in NetCmd.DecGroups(message.Payload))
            {
                bool retired = group.Members == 0 && peer.SentGroups.Remove(group.Id);
                if (retired) fast = false;
                if (!VisibleGroupFor(owner, group))
                {
                    // A retirement needs the identity, never the last hidden position.
                    if (retired) visible.Add(new GroupState { Id = group.Id, Owner = group.Owner });
                    continue;
                }
                if (group.Members > 0 && !Shared(owner, group.Owner) && group.CharacterIds.Length > 0)
                {
                    var visibleMembers = new List<string>();
                    foreach (string id in group.CharacterIds)
                        if (!string.IsNullOrEmpty(id) && CharacterVisible(owner, id)) visibleMembers.Add(id);
                    if (visibleMembers.Count == 0) continue;
                    group.CharacterIds = visibleMembers.ToArray();
                }
                visible.Add(group);
                if (group.Members > 0)
                {
                    string[] previous;
                    if (!peer.SentGroups.TryGetValue(group.Id, out previous)
                        || !NetGroups.SameIdentities(previous, group.CharacterIds))
                    {
                        peer.SentGroups[group.Id] = group.CharacterIds;
                        fast = false;
                    }
                }
                if (group.CharacterIds != null) foreach (string id in group.CharacterIds)
                    if (!string.IsNullOrEmpty(id)) peer.Characters.Add(id);
            }
            if (skipEmptyDeltas && visible.Count == 0) return null;
            NetMessage filtered = NetCmd.EncGroups(visible);
            filtered.PreferFast = fast;
            return filtered;
        }

        public static void ResetPeer(string owner)
        { if (!string.IsNullOrEmpty(owner)) Peers.Remove(owner); }

        private static NetMessage FilterMovement(string owner, NetMessage message)
        {
            Peer peer = For(owner);
            var r = new NetReader(message.Payload);
            int tick = r.I32(), count = (int)r.Var();
            if (message.Type == NetMsg.Snapshot)
            { peer.Movement.Clear(); tick = Math.Max(tick, peer.LastMovementTick); peer.LastMovementTick = tick; }
            else
            {
                if (tick <= peer.LastMovementTick)
                {
                    if (peer.LastMovementTick == int.MaxValue) return null;
                    tick = peer.LastMovementTick + 1;
                }
                peer.LastMovementTick = tick;
            }
            var kept = new List<UnitSample>(); var gone = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var unit = new UnitSample { Id = r.I32(), Kind = r.U8(),
                    X = NetFixed.ToMeters(r.I32()), Z = NetFixed.ToMeters(r.I32()), Count = r.U8() };
                if (Shared(owner, NetCoop.OwnerOfSquad(unit.Id)) || CanSee(owner, unit.X, unit.Z))
                { kept.Add(unit); peer.Movement.Add(unit.Id); }
                else if (peer.Movement.Remove(unit.Id)) gone.Add(unit.Id);
            }
            if (message.Type == NetMsg.Delta && r.HasMore())
            {
                int removed = (int)r.Var();
                for (int i = 0; i < removed; i++) { int id = r.I32(); if (peer.Movement.Remove(id)) gone.Add(id); }
            }
            var w = new NetWriter().I32(tick).Var((uint)kept.Count);
            foreach (UnitSample unit in kept) w.I32(unit.Id).U8(unit.Kind)
                .I32(NetFixed.FromMeters(unit.X)).I32(NetFixed.FromMeters(unit.Z)).U8(unit.Count);
            if (message.Type == NetMsg.Delta)
            { w.Var((uint)gone.Count); foreach (int id in gone) w.I32(id); }
            return new NetMessage(message.Type, w.Build());
        }

        private static NetMessage FilterWave(string owner, NetMessage message)
        {
            WaveState wave = NetCmd.DecWave(message.Payload);
            Peer peer = For(owner);
            WaveState visible = WaveFor(owner, wave);
            if (visible == null) return null;
            HashSet<string> sent;
            if (!peer.Waves.TryGetValue(wave.Id, out sent)) sent = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in visible.Retired) sent.Remove(id);
            foreach (WaveGroup group in visible.Groups) sent.Add(group.HostGroupId);
            if (sent.Count == 0) peer.Waves.Remove(wave.Id); else peer.Waves[wave.Id] = sent;
            return NetCmd.EncWave(visible);
        }

        private static NetMessage FilterBuildings(string owner, NetMessage message, bool skipEmptyDeltas)
        {
            Peer peer = For(owner);
            var kept = new List<BuildingOp>();
            foreach (BuildingOp op in NetCmd.DecBuildings(message.Payload))
            {
                if (op.Op == BuildingOp.OpRemove)
                {
                    if (peer.Buildings.Remove(op.Key)) kept.Add(op);
                    peer.VisibleBuildings.Remove(op.Key);
                    peer.Structures.Remove(op.Key);
                    continue;
                }
                Vector3 position;
                bool knownBefore = peer.Buildings.TryGetValue(op.Key, out position);
                StructurePosition indexed;
                bool located = StructurePositions().TryGetValue(op.Key, out indexed);
                string seat = located ? indexed.Owner : NetCoop.IndexedStructureOwner(op.Key);
                if (op.Op == BuildingOp.OpCreate)
                    position = new Vector3(op.X, 0f, op.Z);
                else if (op.Op == BuildingOp.OpAdopted)
                {
                    if (located) position = indexed.Position;
                    else if (!knownBefore && !Shared(owner, seat)) continue;
                }
                else if (!knownBefore || !peer.VisibleBuildings.Contains(op.Key)) continue;
                if (!Shared(owner, seat) && !CanSee(owner, position.x, position.z)) continue;
                if (op.Op == BuildingOp.OpCreate || op.Op == BuildingOp.OpAdopted)
                {
                    if (op.Op == BuildingOp.OpCreate && knownBefore && peer.VisibleBuildings.Contains(op.Key)
                        && !peer.NewlyVisibleBuildings.Contains(op.Key)) continue;
                    peer.Buildings[op.Key] = position;
                    peer.VisibleBuildings.Add(op.Key);
                }
                kept.Add(op);
            }
            return skipEmptyDeltas && kept.Count == 0 ? null : NetCmd.EncBuildings(kept);
        }

        private struct StructurePosition
        {
            public Vector3 Position;
            public string Owner;
        }

        private static Dictionary<string, StructurePosition> StructurePositions()
        {
            IReadOnlyList<WorldBuilding> snapshot = NetPatches.CurrentBuildings;
            if (_structureOwnerRevision == NetCoop.OwnershipRevision && _structureBaseRevision == NetBases.Revision
                && ReferenceEquals(_placeables, snapshot))
                return _structureCache;
            var positions = new Dictionary<string, StructurePosition>(StringComparer.Ordinal);
            foreach (NetBases.Base item in NetBases.All)
                if (item != null && !string.IsNullOrEmpty(item.Key))
                    positions[item.Key] = new StructurePosition { Position = new Vector3(item.X, 0f, item.Z), Owner = item.Owner };
            foreach (NetCoop.ControlledStructureView item in NetCoop.ControlledStructures)
                if (!string.IsNullOrEmpty(item.Key))
                    positions[item.Key] = new StructurePosition { Position = new Vector3(item.X, 0f, item.Z), Owner = item.Owner };
            if (snapshot != null)
                foreach (WorldBuilding item in snapshot)
                    if (item != null && !string.IsNullOrEmpty(item.Key) && !positions.ContainsKey(item.Key))
                        positions[item.Key] = new StructurePosition { Position = new Vector3(item.X, 0f, item.Z),
                            Owner = NetCoop.IndexedStructureOwner(item.Key) };
            _placeables = snapshot;
            _structureCache = positions;
            _structureOwnerRevision = NetCoop.OwnershipRevision;
            _structureBaseRevision = NetBases.Revision;
            return _structureCache;
        }

        private static bool TryStructurePosition(string key, out Vector3 position, out string owner)
        {
            StructurePosition found;
            if (StructurePositions().TryGetValue(key ?? "", out found))
            { position = found.Position; owner = found.Owner; return true; }
            position = new Vector3(); owner = null; return false;
        }

        private static void CollectSightGroups(List<SightGroup> groups,HashSet<object> seen)
        {
            groups.Clear();seen.Clear();
            AddSightGroups(GameBridge.Member(GameBridge.Resolve("Gameplay.Units.Enemy.GroupsController"), "Groups") as IEnumerable,
                groups, seen);
            AddSightGroups(GameBridge.Member(GameBridge.Resolve("Gameplay.Units.SquadsController"), "Squads") as IEnumerable,
                groups, seen);
        }

        private static void AddSightGroups(IEnumerable source, List<SightGroup> groups, HashSet<object> seen)
        {
            if (source == null) return;
            foreach (object group in source)
            {
                if (!GameBridge.Alive(group) || !seen.Add(group)) continue;
                string id = GameBridge.Member(group, "Id") as string;
                object position = GameBridge.Member(group, "Position");
                if (string.IsNullOrEmpty(id) || !(position is Vector3)) continue;
                Vector3 p = (Vector3)position;
                int handle = NetHost.HandleOf(group);
                groups.Add(new SightGroup { Id = id, Handle = handle, Owner = NetCoop.OwnerOfSquad(handle), X = p.x, Z = p.z });
            }
        }

        public static void Tick(float dt)
        {
            bool live = Live();
            if (!live)
            {
                if (_live) ResetSession();
                return;
            }
            _live = true;
            if (!NetCadence.Due(ref _clock, dt, .1f)) return;
            for (int i = Sensors.Count - 1; i >= 0; i--)
            {
                Sensor sensor = Sensors[i];
                if (!GameBridge.Alive(sensor.Eye.Target) || !GameBridge.Alive(sensor.Source.Target))
                { RemoveSensor(sensor); Sensors.RemoveAt(i); }
            }
            for (int i = Groups.Count - 1; i >= 0; i--)
            {
                object group = Groups[i].Target;
                if (!GameBridge.Alive(group)) { Groups.RemoveAt(i); continue; }
                PresentGroup(group);
            }
            RefreshIconVisibility();
            if (!Hosting() || NetRoom.Count == 0) return;
            // Sight needs group identities and positions, not every character's
            // definition or a second population ownership attribution pass.
            CollectSightGroups(SightGroupsScratch,SightReferencesScratch);
            HashSet<string> connected=ConnectedOwnersScratch;connected.Clear();
            foreach (NetRoom.Entry entry in NetRoom.Snapshot)
            {
                connected.Add(entry.Owner);
                if (entry.Session == null || !entry.Session.Active || !entry.Session.WorldSynchronized) continue;
                NetMessage sight = SightForSamples(entry.Owner,SightGroupsScratch,null,false,trackGroups:true);
                if (sight != null) entry.Session.SendTo(sight);
                NetMessage revoke = TakeMovementRevocations(entry.Owner);
                if (revoke != null) entry.Session.SendTo(revoke);
                Peer peer=For(entry.Owner);
                if(peer.NewlyVisible.Count>0&&SendRevealBaseline!=null)
                    SendRevealBaseline(entry.Session,peer.NewlyVisible);
                peer.NewlyVisible.Clear();
                DiscoverStructures(entry.Owner);
                if(peer.NewlyVisibleBuildings.Count>0&&SendRevealStructuresBaseline!=null)
                    SendRevealStructuresBaseline(entry.Session,peer.NewlyVisibleBuildings);
                peer.NewlyVisibleBuildings.Clear();
            }
            List<string> left=LeftOwnersScratch;left.Clear();
            foreach (string owner in Peers.Keys) if (!connected.Contains(owner)) left.Add(owner);
            foreach (string owner in left) Peers.Remove(owner);
        }

        private static void DiscoverStructures(string owner)
        {
            Peer peer = For(owner);
            HashSet<string> visible = peer.BuildingScratch;
            visible.Clear();
            int owned = 0;
            bool changed = false;
            foreach (KeyValuePair<string, StructurePosition> item in StructurePositions())
            {
                if (!Shared(owner, item.Value.Owner) && !CanSee(owner, item.Value.Position.x, item.Value.Position.z)) continue;
                visible.Add(item.Key);
                if (!string.IsNullOrEmpty(item.Value.Owner))
                {
                    owned++;
                    if (!peer.RosterKeys.Contains(item.Key)) changed = true;
                }
                if (!peer.VisibleBuildings.Contains(item.Key)) peer.NewlyVisibleBuildings.Add(item.Key);
            }
            peer.Structures.IntersectWith(visible);
            peer.BuildingScratch = peer.VisibleBuildings;
            peer.VisibleBuildings = visible;
            if (changed || owned != peer.RosterKeys.Count)
                peer.Session.SendTo(NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs()));
        }

        internal static void RetainGuestScene()
        {
            // Revisions belong to the connection. The next roster and sight message
            // must still be able to retract objects displayed in this paused city.
            _remoteRevision = 0;
        }

        public static void ResetSession()
        {
            _rendering = _resetting = true;
            try
            {
            foreach (WeakReference reference in Groups)
            {
                object group = reference.Target;
                if (!GameBridge.Alive(group)) continue;
                View view;
                if (!_views.TryGetValue(group, out view)) continue;
                Unwatch(group, view);
                if (NativeVisible(group))
                {
                    if (view.PointerHidden) Invoke(view.Pointer, "ShowImmediately");
                    if (view.VehicleHidden) Invoke(view.Vehicle, "Show");
                    RestoreModels(view);
                }
            }
            foreach (WeakReference reference in Icons)
            {
                object icon = reference.Target;
                if (!GameBridge.Alive(icon)) continue;
                object structure = GameBridge.Member(icon, "_structure");
                if (GameBridge.Alive(structure))
                {
                    if (_iconViews.TryGetValue(icon, out IconView iconState) && iconState.Hidden)
                        SetPart(icon, true);
                    Invoke(icon, "RefreshState");
                }
            }
            Groups.Clear(); Icons.Clear(); Sensors.Clear(); Peers.Clear(); _remote = null;
            SightGroupsScratch.Clear();SightReferencesScratch.Clear();
            ConnectedOwnersScratch.Clear();LeftOwnersScratch.Clear();
            SensorCells.Clear(); MaxSensorRadius.Clear();
            _iconViews = new ConditionalWeakTable<object, IconView>();
            _structureCache.Clear(); _placeables = null; _structureOwnerRevision = _structureBaseRevision = -1;
            RemoteStructures.Clear(); HiddenStructures.Clear();
            _views = new ConditionalWeakTable<object, View>(); _sensors = new ConditionalWeakTable<object, Sensor>();
            _remoteRevision = 0; _clock = 0f; _live = false;
            }
            finally { _rendering = _resetting = false; }
        }

        public static void RemoveAll()
        {
            _active = null;
            ResetSession();
            Harmony.UnpatchAll(HarmonyId);
            _observer = null; _hosting = null;
            _groupType = _characterType = _finderObserver = null;
            _finderAdd = _fogAdd = null;
        }
    }
}
