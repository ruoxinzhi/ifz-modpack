using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class PlayerVisionBoundaryRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }
    private static object Field(Type type, string name)
    { return type.GetField(name, Hidden).GetValue(null); }
    private sealed class Eye { public bool DetectionEnabled { get; set; } = true; }
    public sealed class Display
    {
        public bool activeSelf { get; private set; } = true;
        public void SetActive(bool value) { activeSelf = value; }
    }
    public sealed class Model
    {
        public Display gameObject { get; } = new Display();
        public Person Person;
        public object GetComponentInParent(Type type) { return type == typeof(Person) ? Person : null; }
        public void EnableRenderer()
        { if (NetVision.RendererPrefix(this)) gameObject.SetActive(true); }
    }
    private sealed class MapBuilding
    {
        public string GetId() { return "scouted-workshop"; }
        public readonly MapPanels InfoPanelController = new MapPanels();
    }
    private sealed class MapPanels
    {
        public MapPanel CurrentDisplayedPanel;
        public void ClearCurrentPanel(bool second) { if (!second) CurrentDisplayedPanel = null; }
    }
    private sealed class MapPanel
    {
        public MapBuilding Structure;
        public bool Closed;
        public void ClosePanel() { Closed = true; }
    }
    private sealed class MapIcon
    {
        public readonly MapBuilding _structure = new MapBuilding();
        public readonly Display gameObject = new Display();
        public void RefreshState() { gameObject.SetActive(true); NetVision.IconPostfix(this); }
    }
    public sealed class Person : UnityEngine.Object
    {
        public static int IdentityReads, ViewReads;
        public string Identity;
        private readonly Model _view;
        public object CharacterInfo { get; set; }
        public Person(string id) { Identity = id; _view = new Model { Person = this }; }
        public string Id { get { IdentityReads++; return Identity; } }
        public Model View { get { ViewReads++; return _view; } }
        public Group IGroup { get; set; }
        public Display gameObject { get; } = new Display();
        public Vector3? IndividualPosition;
        public string Fraction { get; set; }
        public Vector3 Position { get { return IndividualPosition ?? (IGroup == null ? new Vector3() : IGroup.Position); } }
        public bool Inside;
        public bool IsInsideEnterable() { return Inside; }
        public void EnableObjectAndRenderer()
        { _view.EnableRenderer(); gameObject.SetActive(true); NetVision.CharacterPostfix(this); }
        public bool ModelActive { get { return _view.gameObject.activeSelf; } }
    }
    public sealed class Pointer
    {
        public bool Shown = true;
        public void HideImmediately() { Shown = false; }
        public void ShowImmediately() { Shown = true; }
    }
    public sealed class Group : UnityEngine.Component
    {
        public static int CharacterListReads;
        public string Id { get; set; }
        public string Type { get { return "inf_human"; } }
        public string Fraction { get { return "Player"; } }
        public Vector3 Position { get { return transform.position; } }
        private readonly List<Person> _characters = new List<Person>();
        public List<Person> Characters { get { CharacterListReads++; return _characters; } }
        public Pointer Pointer { get; } = new Pointer();
        public bool NativeVisible = true, RefuseRetirement;
        public event Action<int> CharactersNumberChanged;
        public event Action OnCharactersSwaped;
        public event Action<Group> OnEmpty;
        public bool IsVisible() { return NativeVisible; }
        public void Add(Person person)
        { person.IGroup = this; Characters.Add(person); CharactersNumberChanged?.Invoke(Characters.Count); }
        public void Swap(int index, Person person)
        { person.IGroup = this; Characters[index] = person; OnCharactersSwaped?.Invoke(); }
        public void Show()
        {
            NativeVisible = true;
            foreach (Person person in Characters) if (!person.Inside) person.EnableObjectAndRenderer();
            NetVision.GroupShownPostfix(this);
        }
        public void KillAllCharacters() { if (!RefuseRetirement) Characters.Clear(); }
        public void Retire(bool destroy)
        { OnEmpty?.Invoke(this); if (destroy) UnityEngine.Object.Destroy(this); }
    }
    public sealed class Controller
    {
        public List<Group> Groups { get; } = new List<Group>();
        public List<Group> Squads { get; } = new List<Group>();
    }
    public sealed class Swarm : UnityEngine.Component
    {
        public List<Group> Groups { get; } = new List<Group>();
        public List<Group> VirtualGroups { get; } = new List<Group>();
    }
    private sealed class Link : INetLink
    {
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return false; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { Sent.Add(message); }
        public bool TryReceive(out NetMessage message) { message = null; return false; }
        public void Tick(float delta) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<string, Type> _types;
        private readonly Dictionary<string, Type> _oldTypes;
        private readonly List<object> _roots = new List<object>();
        internal readonly Link Link = new Link();
        internal readonly NetSession Session;
        internal Fixture(bool connected = false)
        {
            foreach (Type owner in new[] { typeof(NetGroups), typeof(NetHorde), typeof(NetHost), typeof(NetUnits) })
                foreach (FieldInfo field in owner.GetFields(Hidden))
                    if (!field.IsInitOnly && !field.IsLiteral) _saved[field] = field.GetValue(null);
            _types = (Dictionary<string, Type>)Field(typeof(ReflectionUtil), "Resolved");
            _oldTypes = new Dictionary<string, Type>(_types);
            NetVision.RemoveAll(); NetPact.Reset(); NetCoop.Reset(); NetBases.Reset(); NetGroups.Reset(); NetPeerRegistry.Reset(); NetRoom.Reset();
            for (int i = 0; i < 4; i++) NetPeerRegistry.Join("vision-boundary-" + i, "vision-boundary-" + i);
            Set(typeof(NetVision), "_observer", (Func<string>)(() => "p1"));
            Set(typeof(NetVision), "_active", (Func<bool>)(() => true));
            Set(typeof(NetVision), "_hosting", (Func<bool>)(() => true));
            Set(typeof(NetVision), "_characterType", typeof(Person));
            AddSensor("p1", 0f);
            if (connected)
            {
                Session = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true };
                Session.HostOn(Link, 0);
                typeof(NetSession).GetField("_phase", Instance).SetValue(Session, NetPhase.Active);
                typeof(NetSession).GetProperty("WorldSynchronized").SetValue(Session, true, null);
                NetRoom.Add("p1", Session);
            }
        }
        internal Eye AddSensor(string owner, float x)
        {
            Type type = typeof(NetVision).GetNestedType("Sensor", BindingFlags.NonPublic);
            object sensor = Activator.CreateInstance(type), eye = new Eye(), source = new object();
            _roots.Add(eye); _roots.Add(source);
            type.GetField("Eye").SetValue(sensor, new WeakReference(eye));
            type.GetField("Source").SetValue(sensor, new WeakReference(source));
            typeof(NetVision).GetMethod("IndexSensor", Hidden).Invoke(null, new object[] { sensor, owner, new Vector3(x, 0, 0), 50f });
            return (Eye)eye;
        }
        internal void Bind(Controller controller)
        {
            _types["Gameplay.Units.Enemy.GroupsController"] = typeof(Controller);
            _types["Gameplay.Units.SquadsController"] = typeof(Controller);
            Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
            var resolved = (Dictionary<Type, object>)Field(typeof(GameBridge), "Resolved");
            var at = (Dictionary<Type, float>)Field(typeof(GameBridge), "ResolvedAt");
            resolved[typeof(Controller)] = controller; at[typeof(Controller)] = Time.unscaledTime;
            Set(typeof(NetGroups), "_bound", true);
            Set(typeof(NetGroups), "_groups", typeof(Controller).GetProperty("Groups"));
            Set(typeof(NetGroups), "_id", typeof(Group).GetProperty("Id"));
            Set(typeof(NetGroups), "_type", typeof(Group).GetProperty("Type"));
            Set(typeof(NetGroups), "_characters", typeof(Group).GetProperty("Characters"));
            Set(typeof(NetGroups), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetGroups), "_position", typeof(Transform).GetProperty("position"));
        }
        public void Dispose()
        {
            Session?.Dispose(); NetRoom.Reset(); NetVision.RemoveAll(); NetGroups.Reset(); NetPact.Reset(); NetCoop.Reset(); NetBases.Reset();
            ((IDictionary)Field(typeof(NetHorde), "Mirrors")).Clear();
            ((IDictionary)Field(typeof(NetHorde), "Seen")).Clear();
            foreach (var saved in _saved) saved.Key.SetValue(null, saved.Value);
            _types.Clear(); foreach (var pair in _oldTypes) _types[pair.Key] = pair.Value;
            Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
            GameBridge.ClearResolveCache(); GC.KeepAlive(_roots);
        }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        PrefilteredWave(check); DestroyedCharacter(check); Diplomacy(check); Buildings(check);
        Presentation(check); ConnectedPopulation(check); PartialMirror(check);
        BaselineTransport(check); ProtocolTransport(check); SynchronizingSight(check);
        NewlyVisibleUnitDefinition(check);
        SharedUnitDelivery(check);
        ResidentCorrectionBursts(check);
        PartialGroupMembershipVisibility(check);
        ReplacedConnection(check); LoadingWorldBaseline(check); RepeatedBaselineMovement(check);
        StructureRevealRouting(check); StructureVisibilityChanges(check); VisibilityWithdrawal(check);
        ReconnectVisibility(check);
        GroupRosterScale(check);
        YieldedMembershipChange(check);
        YieldedNativeRetirement(check, false);
        YieldedNativeRetirement(check, true);
        PowerVision(check);
        PowerTransport(check);
    }

    private static void PowerVision(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            NetCoop.RegisterControlledStructure("power-visible", "p1", 0f, 0f, null);
            NetCoop.RegisterControlledStructure("power-hidden", "p2", 100000f, 100000f, null);
            Type stateType = typeof(NetPower).GetNestedType("State", BindingFlags.NonPublic);
            MethodInfo encode = typeof(NetPower).GetMethod("EncodeState", Hidden);
            MethodInfo packet = typeof(NetPower).GetMethod("Packet", Hidden);
            Func<string, byte[]> body = delegate(string key)
            {
                object state = Activator.CreateInstance(stateType, true);
                stateType.GetField("Key").SetValue(state, key);
                stateType.GetField("Owner").SetValue(state, key == "power-visible" ? "p1" : "p2");
                stateType.GetField("Resource").SetValue(state, "");
                return (byte[])encode.Invoke(null, new[] { state });
            };
            var bodies = new List<byte[]> { body("power-visible"), body("power-hidden") };
            NetMessage raw = (NetMessage)packet.Invoke(null, new object[] { bodies });
            NetMessage filtered = NetVision.FilterFor("p1", raw);
            NetReader reader = filtered == null ? null : new NetReader(filtered.Payload);
            byte kind = reader == null ? (byte)255 : reader.U8();
            int count = reader == null ? 0 : reader.U8();
            string key = count == 1 ? reader.Text() : null;
            check("Player vision power: a state batch cannot reveal another colony's hidden structure",
                kind == 1 && count == 1 && key == "power-visible",
                "kind=" + kind + " count=" + count + " first=" + key);
            NetMessage remove(string id) => new NetMessage(NetMsg.PowerState, new NetWriter().U8(4).Text(id).Build());
            check("Player vision power: only previously disclosed keys can be withdrawn, exactly once",
                NetVision.FilterFor("p1", remove("power-hidden")) == null
                && NetVision.FilterFor("p1", remove("power-visible")) != null
                && NetVision.FilterFor("p1", remove("power-visible")) == null, "visible and hidden tombstones");
        }
    }

    private static void PowerTransport(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            var active = NetPower.Active; var guest = NetPower.GuestMode; var publish = NetPower.Publish;
            var snapshot = NetStructureOrders.Snapshot;
            float now = Time.unscaledTime, dt = Time.unscaledDeltaTime;
            try
            {
                NetPower.Reset(); NetStructureOrders.Reset();
                NetPower.Active = () => true; NetPower.GuestMode = () => false; NetPower.Publish = NetRoom.Broadcast;
                var grid = new PowerGridData();
                var grids = new PowerGridsController(); grids.PowerGrids.Add(grid);
                var wires = new MapEssentials.MapObjects.Electricity.ElectricController();
                var router = new Gameplay.ObjectOnMap.PlaceableObjectsController { ElectricController = wires };
                var pole = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "mine-pole" };
                var other = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "private-pole" };
                var plant = new PowerCompatibilityRegressionTests.PowerBuilding { Id = "private-plant", Production = 12 };
                var load = new PowerCompatibilityRegressionTests.PowerBuilding { Id = "private-load" };
                var structures = new List<object> { pole, other, plant, load };
                NetStructureOrders.Snapshot = () => structures;
                NetCoop.BindStructureKey(pole.Id, "p1");
                foreach (string id in new[] { other.Id, plant.Id, load.Id })
                {
                    NetCoop.BindStructureKey(id, "p2");
                    NetCoop.RegisterControlledStructure(id, "p2", 1000f, 0f, null);
                }
                grid.ConnectedElectricPoles.AddRange(new object[] { pole, other });
                grid.Providers.Add(new ProviderView { ProviderStructure = plant });
                grid.PotentialConsumers.Add(load);
                wires.Connections.Add(new MapEssentials.MapObjects.Electricity.ElectricConnection { PoleA = pole, PoleB = other });
                var types = (Dictionary<string, Type>)Field(typeof(ReflectionUtil), "Resolved");
                types[wires.GetType().FullName] = wires.GetType();
                void Bind()
                {
                    foreach (object target in new object[] { grids, router })
                    {
                        types[target.GetType().FullName] = target.GetType();
                        ((IDictionary)Field(typeof(GameBridge), "Resolved"))[target.GetType()] = target;
                        ((IDictionary)Field(typeof(GameBridge), "ResolvedAt"))[target.GetType()] = Time.unscaledTime;
                    }
                    Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
                }
                void Step()
                {
                    fixture.Link.Sent.Clear();
                    Time.unscaledTime += 1.1f; Bind(); NetPower.Tick();
                }
                string Wire(byte kind) => string.Concat(fixture.Link.Sent.Where(m => m.Type == NetMsg.PowerState
                    && m.Payload[0] == kind).Select(m => System.Text.Encoding.UTF8.GetString(m.Payload)));
                string GraphWire() => Wire(2) + Wire(5);
                Time.unscaledTime = 300f; Time.unscaledDeltaTime = .25f; Bind();
                fixture.Link.Sent.Clear();
                fixture.Session.BeginBaseline(NetPower.BaselineStream("p1"));
                for (int i = 0; i < 20 && fixture.Session.SendingBaseline; i++) fixture.Session.Tick(0f);
                bool scoped = GraphWire().Contains(pole.Id) && !GraphWire().Contains("private-") && !Wire(1).Contains("private-");
                var isolated = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "private-extra" };
                NetCoop.BindStructureKey(isolated.Id, "p2"); grid.ConnectedElectricPoles.Add(isolated);
                Step();
                bool silent = GraphWire() == "" && Wire(1) == "" && Wire(4) == "";
                Eye eye = fixture.AddSensor("p1", 1000f);
                Step();
                bool revealed = Wire(1).Contains(plant.Id) && GraphWire().Contains(plant.Id)
                    && GraphWire().Contains(other.Id) && !GraphWire().Contains(isolated.Id);
                eye.DetectionEnabled = false; Step();
                bool revoked = Wire(4).Contains(plant.Id) && Wire(1) == "" && GraphWire() != "" && !GraphWire().Contains("private-");
                Step();
                check("Player vision power: baseline and changes hide private endpoints, reveal and revoke unchanged assets",
                    scoped && silent && revealed && revoked && GraphWire() == "" && Wire(4) == "",
                    "scoped=" + scoped + " silent=" + silent + " revealed=" + revealed + " revoked=" + revoked);
                var secondLink = new Link();
                using (var second = new NetSession(NetRole.Host, "1.4") { Diagnostic = true })
                {
                    second.HostOn(secondLink, 0);
                    typeof(NetSession).GetField("_phase", Instance).SetValue(second, NetPhase.Active);
                    NetRoom.Add("p2", second);
                    for (int i = 0; i < 600; i++)
                    {
                        var privatePole = new MapEssentials.MapObjects.Electricity.ElectricPole
                            { Id = "private-" + i + "-配电设施联机测试" };
                        NetCoop.BindStructureKey(privatePole.Id, "p2");
                        grid.ConnectedElectricPoles.Add(privatePole);
                    }
                    var mine = new MapEssentials.MapObjects.Electricity.ElectricPole { Id = "added-while-joining" };
                    NetCoop.BindStructureKey(mine.Id, "p1");
                    grid.ConnectedElectricPoles.Add(mine);
                    second.BeginBaseline(NetPower.BaselineStream("p2"));
                    Step();
                    for (int i = 0; i < 40 && second.SendingBaseline; i++) second.Tick(0f);
                    var pieces = secondLink.Sent.Where(m => m.Type == NetMsg.PowerState && m.Payload[0] == 2).ToList();
                    bool isolatedParts = pieces.All(m => NetVision.FilterFor("p1", m) == null);
                    var json = new System.Text.StringBuilder();
                    foreach (var piece in pieces)
                    {
                        var r = new NetReader(piece.Payload);
                        r.U8(); r.I32(); r.U16(); r.U16(); json.Append(r.Text());
                    }
                    var secondView = Newtonsoft.Json.JsonConvert.DeserializeObject<NetPower.Graph>(json.ToString());
                    bool separate = GraphWire().Contains(mine.Id) && !GraphWire().Contains("private-")
                        && secondView != null && secondView.Grids.Count == 1
                        && secondView.Grids[0].Poles.Contains("private-599-配电设施联机测试")
                        && !secondView.Grids[0].Poles.Contains(pole.Id) && secondView.Links.Count == 0;
                    secondLink.Sent.Clear(); Step();
                    check("Player vision power: a late join has independent multipart topology and cannot consume another seat's edits",
                        pieces.Count >= 2 && isolatedParts && separate && GraphWire() == ""
                        && !secondLink.Sent.Any(m => m.Type == NetMsg.PowerState),
                        "parts=" + pieces.Count + " isolated=" + isolatedParts + " independent=" + separate);
                    NetRoom.Remove("p2");
                }
            }
            finally
            {
                Time.unscaledTime = now; Time.unscaledDeltaTime = dt;
                NetPower.Reset(); NetStructureOrders.Reset(); NetPower.Active = active;
                NetPower.GuestMode = guest; NetPower.Publish = publish; NetStructureOrders.Snapshot = snapshot;
            }
        }
    }

    private static IEnumerable<NetMessage> BaselineFrames(NetMessage message, bool pauseFirst = false)
    {
        if (pauseFirst) yield return null;
        yield return message;
    }

    private static IEnumerable<NetMessage> ScoutingFrames(NetMessage message)
    {
        yield return NetVision.InitialSightFor("p1");
        yield return message;
    }

    private static void BaselineTransport(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            var groups = NetCmd.EncGroups(new List<GroupState> {
                new GroupState { Id = "my-stream-group", Draft = "inf_human", Owner = "p1", Members = 1, X = 10f },
                new GroupState { Id = "hidden-stream-group", Draft = "inf_human", Owner = "p2", Members = 1, X = 500f } });
            fixture.Link.Sent.Clear();
            fixture.Session.BeginBaseline(BaselineFrames(groups));
            for (int i = 0; i < 20 && fixture.Session.SendingBaseline; i++) fixture.Session.Tick(0f);
            var delivered = fixture.Link.Sent.Where(m => m.Type == NetMsg.Groups)
                .SelectMany(m => NetCmd.DecGroups(m.Payload)).ToList();
            check("Player vision transport: generated initial baselines exclude hidden groups before the ready marker",
                delivered.Count == 1 && delivered[0].Id == "my-stream-group"
                    && fixture.Link.Sent.Last().Type == NetMsg.BaselineReady && fixture.Session.WorldSynchronized,
                "delivered=" + string.Join(",", delivered.Select(g => g.Id)));

            fixture.Link.Sent.Clear();
            fixture.Session.BeginBaseline(BaselineFrames(groups, true));
            NetMessage delta = new NetMessage(NetMsg.Delta, new NetWriter().I32(42).Var(1)
                .I32(900).U8(0).I32(NetFixed.FromMeters(10f)).I32(0).U8(1).Var(0).Build());
            fixture.Session.SendTo(delta);
            for (int i = 0; i < 20 && fixture.Session.SendingBaseline; i++) fixture.Session.Tick(0f);
            var updates = fixture.Link.Sent.Where(m => m.Type == NetMsg.Delta).ToList();
            check("Player vision transport: a deferred update is filtered once and precedes ready",
                updates.Count == 1 && new NetReader(updates[0].Payload).I32() == 42
                    && fixture.Link.Sent.Last().Type == NetMsg.BaselineReady,
                "updates=" + updates.Count + " tick=" + (updates.Count == 0 ? -1 : new NetReader(updates[0].Payload).I32()));
        }
    }

    private static void ProtocolTransport(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var session = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true })
        {
            session.HostOn(fixture.Link, 0);
            typeof(NetSession).GetField("_phase", Instance).SetValue(session, NetPhase.Active);
            fixture.Link.Sent.Clear();
            session.SendTo(NetCmd.EncGroups(new List<GroupState> {
                new GroupState { Id = "unregistered", Draft = "inf_human", Members = 1, X = 10f } }));
            check("Player vision transport: an unregistered active peer receives no scoped world data",
                fixture.Link.Sent.Count == 0, "registered recipient knowledge is required when scouting is configured");
            NetVision.RemoveAll();
            NetMessage protocol = new NetMessage(NetMsg.Event, new NetWriter().Text("protocol fixture").Build());
            session.SendTo(protocol);
            check("Player vision transport: protocol sessions without scouting retain their outbound messages",
                fixture.Link.Sent.Count == 1 && ReferenceEquals(fixture.Link.Sent[0], protocol),
                "diagnostic transport does not require a gameplay colony");
        }
    }

    private static void SharedUnitDelivery(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        using (var other = new NetSession(NetRole.Host, "1.4.2") { Diagnostic = true })
        {
            var link = new Link();
            other.HostOn(link, 0);
            typeof(NetSession).GetField("_phase", Instance).SetValue(other, NetPhase.Active);
            NetRoom.Add("p2", other);
            fixture.AddSensor("p2", 100f);
            fixture.Link.Sent.Clear(); link.Sent.Clear();
            var rows = new List<UnitState> {
                new UnitState { Id = "private", Owner = "p1", X = 10f, Info = "private details" },
                new UnitState { Id = "shared", Owner = "p1", X = 100f, Info = "visible" }
            };
            NetMessage source = NetCmd.EncUnits(rows);
            source.PreferFast = true;
            NetRoom.Broadcast(source);
            NetMessage all = fixture.Link.Sent.Single(), part = link.Sent.Single();
            var expected = NetCmd.EncUnits(new List<UnitState> { rows[1] });
            check("Player vision transport: fully visible unit bytes are reused without sharing seat-specific delivery flags",
                ReferenceEquals(all.Payload, source.Payload) && !ReferenceEquals(all, source)
                    && source.PreferFast && !all.PreferFast && !part.PreferFast
                    && part.Payload.SequenceEqual(expected.Payload),
                "full=" + all.Payload.Length + " partial=" + part.Payload.Length);
            fixture.Link.Sent.Clear(); link.Sent.Clear();
            NetRoom.Broadcast(new NetMessage(NetMsg.Units, source.Payload.Concat(new byte[] { 99 }).ToArray()));
            check("Player vision transport: unknown trailing bytes never pass through a unit projection",
                fixture.Link.Sent.Single().Payload.SequenceEqual(source.Payload)
                    && link.Sent.Single().Payload.SequenceEqual(expected.Payload), "only decoded rows belong in the result");
        }
    }

    private static void ResidentCorrectionBursts(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            UnityEngine.Object[] old;
            bool hadScene = Resources.All.TryGetValue(typeof(Zenject.SceneContext), out old);
            float now = Time.unscaledTime;
            var citizens = new Controllers.CharacterLogic.CitizensController();
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Controllers.CharacterLogic.CitizensController)] = citizens;
            var people = new List<PopulationRegressionTests.Resident>();
            try
            {
                Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
                GameBridge.ClearResolveCache(); NetUnits.Unbind();
                Set(typeof(NetUnits), "_bound", true);
                Set(typeof(NetUnits), "_id", typeof(PopulationRegressionTests.Resident).GetProperty("Id"));
                Set(typeof(NetUnits), "_position", typeof(PopulationRegressionTests.Resident).GetProperty("Position"));
                Set(typeof(NetUnits), "_transform", null);
                Set(typeof(NetUnits), "_citizens", citizens.GetType().GetProperty("Citizens"));
                Set(typeof(NetUnits), "_workers", null);
                NetUnits.MaxPerTick = 400;
                for (int i = 0; i < 399; i++)
                {
                    var resident = new PopulationRegressionTests.Resident { Id = "burst-" + i,
                        CharacterInfo = new { Age = 31, Details = new string('x', 320) } };
                    citizens.Citizens.Add(resident); people.Add(resident);
                }
                List<UnitState> Send(float time)
                {
                    Time.unscaledTime = time;
                    fixture.Link.Sent.Clear();
                    List<UnitState> rows = NetUnits.Collect();
                    if (rows.Count > 0)
                    {
                        NetMessage message = NetCmd.EncUnits(rows);
                        message.PreferFast = !NetUnits.LastCollectedNeedsReliable;
                        NetRoom.Broadcast(message);
                    }
                    return fixture.Link.Sent.SelectMany(m => NetCmd.DecUnits(m.Payload)).ToList();
                }

                int first = Send(30f).Count(p => !string.IsNullOrEmpty(p.Info));
                foreach (var person in people) person.Position = new Vector3(18f, 0f, 1f);
                int moved = Send(30.1f).Count;
                int stopped = Send(30.2f).Count;
                bool reliable = fixture.Link.Sent.Count == 1 && !fixture.Link.Sent[0].PreferFast;
                var corrected = new HashSet<string>(); int peak = 0;
                for (int tick = 3; tick <= 54; tick++)
                {
                    var updates = Send(30f + tick * .1f);
                    peak = Math.Max(peak, updates.Count);
                    foreach (var row in updates) corrected.Add(row.Id);
                }
                check("Resident burst: group stop stays reliable and periodic position corrections stay staggered",
                    first == 399 && moved == 399 && stopped == 399 && reliable && peak <= 48 && corrected.Count == 399,
                    "first=" + first + " moved=" + moved + " stopped=" + stopped + " reliable=" + reliable
                        + " corrected=" + corrected.Count + " peak=" + peak);

                for (int tick = 55; tick < 108; tick++) Send(30f + tick * .1f);
                citizens.Citizens.Add(new PopulationRegressionTests.Resident { Id = "burst-new",
                    CharacterInfo = new { Age = 1 } });
                people[395].Position = new Vector3(20f, 0f, 1f);
                people[396].IsSoldier = true;
                int maxDefinitions = 0, total = 0;
                var identities = new HashSet<string>(); bool fresh = false;
                for (int tick = 133; tick <= 156; tick++)
                {
                    var updates = Send(30f + tick * .1f);
                    if (tick == 133)
                        fresh = updates.Any(p => p.Id == "burst-new" && !string.IsNullOrEmpty(p.Info))
                            && updates.Any(p => p.Id == "burst-395" && p.X == 20f)
                            && updates.Any(p => p.Id == "burst-396" && p.Soldier)
                            && !fixture.Link.Sent.Single().PreferFast;
                    int count = 0;
                    foreach (var row in updates)
                        if (!string.IsNullOrEmpty(row.Info)) { count++; identities.Add(row.Id); }
                    total += count; maxDefinitions = Math.Max(maxDefinitions, count);
                }
                check("Resident burst: a long frame cannot bunch periodic definitions or block births, movement or roles",
                    fresh && identities.Count > 300 && identities.Count == total && maxDefinitions <= 40,
                    "fresh=" + fresh + " corrected=" + identities.Count + " total=" + total + " peak=" + maxDefinitions);
            }
            finally
            {
                Time.unscaledTime = now;
                NetUnits.Unbind();
                if (hadScene) Resources.All[typeof(Zenject.SceneContext)] = old;
                else Resources.All.Remove(typeof(Zenject.SceneContext));
            }
        }
    }

    private static void NewlyVisibleUnitDefinition(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            IDictionary index = (IDictionary)Field(typeof(NetUnits), "Index");
            var savedIndex = new Dictionary<string, object>();
            foreach (DictionaryEntry entry in index) savedIndex[(string)entry.Key] = entry.Value;
            try
            {
                index.Clear();
                Set(typeof(NetUnits), "_bound", true);
                Set(typeof(NetUnits), "_characterType", typeof(Person));
                Set(typeof(NetUnits), "_id", typeof(Person).GetProperty("Id"));
                Set(typeof(NetUnits), "_position", typeof(Person).GetProperty("Position"));
                Set(typeof(NetUnits), "_transform", null);
                var group = new Group { Id = "late-visible-group" };
                group.transform.position = new Vector3(100f, 0f, 0f);
                var person = new Person("late-visible-person")
                {
                    IGroup = group,
                    CharacterInfo = new Dictionary<string, string> { { "Name", "Visible later" } }
                };
                index[person.Identity] = person;

                fixture.Link.Sent.Clear();
                fixture.Session.SendTo(NetCmd.EncUnits(new List<UnitState>
                {
                    new UnitState { Id = person.Identity, Owner = "p2", X = 100f, Info = "{\"Name\":\"Visible later\"}" }
                }));
                fixture.Session.SendTo(NetCmd.EncCombat(new List<CombatState>
                    { new CombatState { Id = "not-in-sight", Hp01 = .4f } }));
                fixture.Session.SendTo(NetCmd.EncGroups(new List<GroupState>
                    { new GroupState { Id = group.Id, Owner = "p2", Members = 1, X = 100f } }));
                fixture.Session.SendTo(NetCmd.EncBuildings(new List<BuildingOp>()));
                int hiddenCount = fixture.Link.Sent.Count;
                check("Player vision transport: empty incremental world updates never occupy the receive budget",
                    hiddenCount == 0, "empty packets=" + hiddenCount);
                fixture.Link.Sent.Clear();
                group.transform.position = new Vector3(10f, 0f, 0f);
                NetMessage nowVisible = NetCmd.EncUnits(new List<UnitState>
                {
                    new UnitState { Id = person.Identity, Owner = "p2", X = 10f }
                });
                nowVisible.PreferFast = true;
                fixture.Session.SendTo(nowVisible);
                NetMessage deliveredMessage = fixture.Link.Sent.Last();
                List<UnitState> delivered = NetCmd.DecUnits(deliveredMessage.Payload);
                check("Player vision transport: first visible unit definition is resent reliably after hidden filtering",
                    hiddenCount == 0 && delivered.Count == 1 && delivered[0].Info.Contains("Visible later")
                        && !deliveredMessage.PreferFast,
                    "hidden=" + hiddenCount + " visible=" + delivered.Count
                        + " definition=" + (delivered.Count > 0 && !string.IsNullOrEmpty(delivered[0].Info))
                        + " reliable=" + !deliveredMessage.PreferFast);
            }
            finally
            {
                index.Clear();
                foreach (KeyValuePair<string, object> entry in savedIndex) index[entry.Key] = entry.Value;
            }
        }
    }

    private static void PartialGroupMembershipVisibility(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            IDictionary index = (IDictionary)Field(typeof(NetUnits), "Index");
            var savedIndex = new Dictionary<string, object>();
            foreach (DictionaryEntry entry in index) savedIndex[(string)entry.Key] = entry.Value;
            try
            {
                index.Clear();
                Set(typeof(NetUnits), "_bound", true);
                Set(typeof(NetUnits), "_characterType", typeof(Person));
                Set(typeof(NetUnits), "_id", typeof(Person).GetProperty("Id"));
                Set(typeof(NetUnits), "_position", typeof(Person).GetProperty("Position"));
                Set(typeof(NetUnits), "_transform", null);
                var controller = new Controller(); fixture.Bind(controller);
                var squad = new Group { Id = "partial-host-squad" };
                squad.transform.position = new Vector3(10f, 0f, 0f);
                var visible = new Person("partial-visible") { Fraction = "Infected", CharacterInfo = new { Name = "npc" } };
                var hidden = new Person("partial-hidden") { Fraction = "Infected", IndividualPosition = new Vector3(100f, 0f, 0f) };
                squad.Add(visible); squad.Add(hidden); controller.Groups.Add(squad);
                List<GroupState> collected = NetGroups.Collect(true);
                Set(typeof(NetHost), "<Bound>k__BackingField", true);
                Set(typeof(NetHost), "_enemyGroups", typeof(Controller).GetProperty("Groups"));
                Set(typeof(NetHost), "_squadGroups", typeof(Controller).GetProperty("Squads"));
                Set(typeof(NetHost), "_groupPosition", typeof(Group).GetProperty("Position"));
                var sample = NetHost.CollectUnits().Single();
                check("Player vision host: native groups expose their member total through Characters",
                    sample.Count == 2 && sample.Id == collected.Single().Handle, "sample count=" + sample.Count);
                var update = NetCmd.EncGroups(collected); update.PreferFast = true;
                fixture.Session.SendTo(update);
                NetMessage projected = fixture.Link.Sent.Last();
                fixture.Session.SendTo(update);
                bool steadyFast = fixture.Link.Sent.Last().PreferFast;
                NetVision.SightFor("p1", collected, true);
                List<GroupState> groups = NetCmd.DecGroups(projected.Payload);
                check("Player vision transport: a visible squad carries only individually visible member identities",
                    groups.Count == 1 && groups[0].Members == 2
                        && groups[0].CharacterIds.Length == 1 && groups[0].CharacterIds[0] == visible.Identity,
                    "groups=" + groups.Count + " total=" + (groups.Count == 0 ? -1 : groups[0].Members)
                        + " projected=" + (groups.Count == 0 ? -1 : groups[0].CharacterIds.Length));
                var reveal = NetVision.RevealMovement("p1", NetGroups.CollectSelected(new HashSet<string> { squad.Id }));
                var tracks = new NetDelta();
                if (reveal != null) { fixture.Session.SendTo(reveal); tracks.ApplyDelta(fixture.Link.Sent.Last()); }
                int handle = collected.Single().Handle;
                check("Partial squad view: newly visible movement matches the group's native roster even with one hidden identity",
                    tracks.CountOf(handle) == 2 && tracks.KindOf(handle) == 1,
                    "members=" + tracks.CountOf(handle) + " kind=" + tracks.KindOf(handle));
                var hits = NetCmd.EncCombat(new List<CombatState> {
                    new CombatState { Id = visible.Identity, Hp01 = .6f }, new CombatState { Id = hidden.Identity, Hp01 = .7f } });
                var wounds = NetCmd.DecCombat(NetVision.FilterFor("p1", hits).Payload);
                check("Partial squad view: combat can resolve a visible NPC outside the resident index",
                    wounds.Count == 1 && wounds[0].Id == visible.Identity, "wounds=" + wounds.Count);
                var members = NetUnits.CollectGroupMembers(collected);
                members.Add(new Person("friendly-soldier") { Fraction = "Player", CharacterInfo = new { Name = "soldier" } });
                var definitions = NetUnits.CollectFull(members);
                check("Partial squad view: revelation sends player definitions without turning NPCs into residents",
                    members.Count == 3 && definitions.Count == 1 && definitions[0].Id == "friendly-soldier",
                    "members=" + members.Count + " definitions=" + definitions.Count);
                visible.IndividualPosition = new Vector3(105f, 0f, 0f);
                check("Partial squad view: a group with every member out of sight produces no reveal movement",
                    NetVision.RevealMovement("p1", collected) == null, "group center is still visible");
                var unseen = NetCmd.DecGroups(NetVision.FilterFor("p1", NetCmd.EncGroups(collected)).Payload);
                NetMessage withdrawn = NetVision.SightFor("p1", collected, false);
                var sight = withdrawn == null ? null : new NetReader(withdrawn.Payload);
                check("Partial squad view: losing every member does not send a false retirement",
                    unseen.Count == 0 && sight != null && sight.I32() > 0 && sight.U16() == 0 && !sight.HasMore(), "groups=" + unseen.Count
                        + " sightChanged=" + (withdrawn != null));
                fixture.Link.Sent.Clear(); NetVision.Tick(.2f);
                foreach (var frame in fixture.Link.Sent.Where(m => m.Type == NetMsg.Delta)) tracks.ApplyDelta(frame);
                check("Partial squad view: loss of the last visible member also withdraws the guest movement track",
                    reveal != null && tracks.CountOf(handle) == 0, "remaining=" + tracks.CountOf(handle));
                visible.IndividualPosition = null; hidden.IndividualPosition = null;
                fixture.Session.SendTo(update);
                var restored = NetCmd.DecGroups(fixture.Link.Sent.Last().Payload);
                check("Partial squad view: changed projections use reliable delivery and steady movement stays fast",
                    !projected.PreferFast && steadyFast && !fixture.Link.Sent.Last().PreferFast,
                    "firstFast=" + projected.PreferFast + " steadyFast=" + steadyFast);
                check("Partial squad view: restored sight sends the complete roster",
                    NetVision.SightFor("p1", collected, false) != null && restored.Count == 1
                        && restored[0].CharacterIds.SequenceEqual(new[] { visible.Identity, hidden.Identity }),
                    "groups=" + restored.Count);
                controller.Groups.Clear(); NetGroups.Collect(true);
                check("Partial squad view: retired host membership no longer reveals wounds",
                    NetCmd.DecCombat(NetVision.FilterFor("p1", hits).Payload).Count == 0, "host group removed");
                Set(typeof(NetVision), "_hosting", (Func<bool>)(() => false));
                NetGroups.Register(squad.Id, squad);
                NetGroups.Apply(groups);
                hidden.EnableObjectAndRenderer();
                check("Partial squad view: the guest hides omitted models even after native renderer activation",
                    visible.ModelActive && !hidden.ModelActive && hidden.gameObject.activeSelf,
                    "visible=" + visible.ModelActive + " hidden=" + hidden.ModelActive);
                Set(typeof(NetHorde), "_groupIsVisible", null);
                Set(typeof(NetHorde), "_groupCharacters", typeof(Group).GetProperty("Characters"));
                Set(typeof(NetHorde), "_characterGameObject", typeof(Person).GetProperty("gameObject"));
                Set(typeof(NetHorde), "_characterView", typeof(Person).GetProperty("View"));
                Set(typeof(NetHorde), "_viewGameObject", typeof(Model).GetProperty("gameObject"));
                Set(typeof(NetHorde), "_gameObjectActiveInHierarchy", null);
                Set(typeof(NetHorde), "_gameObjectActiveSelf", typeof(Display).GetProperty("activeSelf"));
                Set(typeof(NetHorde), "_characterIsInsideEnterable", typeof(Person).GetMethod("IsInsideEnterable"));
                Set(typeof(NetHorde), "_characterEnableObjectAndRenderer", typeof(Person).GetMethod("EnableObjectAndRenderer"));
                visible.View.gameObject.SetActive(false);
                bool repaired = (bool)typeof(NetHorde).GetMethod("EnsureVisible", Hidden).Invoke(null, new object[] { squad });
                check("Partial squad view: infected model repair ignores fog-hidden members and restores visible ones",
                    repaired && visible.ModelActive && !hidden.ModelActive, "repaired=" + repaired);
                NetGroups.Apply(restored);
                check("Partial squad view: restored members recover their models",
                    hidden.ModelActive && visible.ModelActive, "hidden=" + hidden.ModelActive);
                groups[0].FastSequence = 32U;
                NetGroups.Apply(groups);
                restored[0].FastWatermark = 30U;
                NetGroups.Apply(restored);
                check("Partial squad view: a late reliable roster cannot undo a newer fast projection",
                    visible.ModelActive && !hidden.ModelActive, "hidden=" + hidden.ModelActive);
            }
            finally
            {
                index.Clear();
                foreach (KeyValuePair<string, object> entry in savedIndex) index[entry.Key] = entry.Value;
            }
        }
    }

    private static void SynchronizingSight(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            var controller = new Controller();
            var group = new Group { Id = "new-sight-after-baseline" };
            group.transform.position = new Vector3(10f, 0f, 0f); controller.Groups.Add(group);
            fixture.Bind(controller);
            var previous = NetVision.SendRevealBaseline;
            int revealed = 0;
            NetVision.SendRevealBaseline = (session, ids) => { if (ids.Contains(group.Id)) revealed++; };
            try
            {
                fixture.Session.BeginBaseline(BaselineFrames(new NetMessage(NetMsg.Event, new byte[0]), true));
                NetVision.Tick(.1f);
                check("Player vision transport: scouting cannot start a second reveal producer during the initial baseline",
                    revealed == 0, "reveal callbacks before ready=" + revealed);
                for (int i = 0; i < 20 && fixture.Session.SendingBaseline; i++) fixture.Session.Tick(0f);
                NetVision.Tick(.1f);
                check("Player vision transport: a synchronized recipient receives newly visible groups on the next sight poll",
                    revealed == 1, "reveal callbacks after ready=" + revealed);
            }
            finally { NetVision.SendRevealBaseline = previous; }
        }
    }

    private static void ReplacedConnection(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            NetMessage building = NetCmd.EncBuildings(new List<BuildingOp> {
                new BuildingOp { Op = BuildingOp.OpCreate, Key = "reconnect-house", DraftId = "bld_tower", X = 10f } });
            fixture.Session.SendTo(building);
            var nextLink = new Link();
            using (var next = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true })
            {
                next.HostOn(nextLink, 0);
                typeof(NetSession).GetField("_phase", Instance).SetValue(next, NetPhase.Active);
                NetRoom.Add("p1", next); nextLink.Sent.Clear();
                next.BeginBaseline(BaselineFrames(building));
                for (int i = 0; i < 20 && next.SendingBaseline; i++) next.Tick(0f);
                int count = nextLink.Sent.Where(m => m.Type == NetMsg.Buildings)
                    .Sum(m => NetCmd.DecBuildings(m.Payload).Count(op => op.Key == "reconnect-house"));
                check("Player vision transport: replacing a connection for the same owner resends its full building baseline",
                    count == 1 && next.WorldSynchronized, "new connection building creates=" + count);
            }
        }
    }

    private static void LoadingWorldBaseline(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            NetMessage building = NetCmd.EncBuildings(new List<BuildingOp> {
                new BuildingOp { Op = BuildingOp.OpCreate, Key = "loading-house", DraftId = "bld_tower", X = 10f } });
            // The receiver drops world messages while its native city is loading.
            // Transport acceptance cannot stand in for the following full baseline.
            fixture.Session.SendTo(building); fixture.Link.Sent.Clear();
            int previous = 0;
            for (int i = 0; i < 3; i++)
                previous = new NetReader(NetVision.SightFor("p1", new List<GroupState>(), true).Payload).I32();
            fixture.Session.BeginBaseline(ScoutingFrames(building));
            for (int i = 0; i < 20 && fixture.Session.SendingBaseline; i++) fixture.Session.Tick(0f);
            int count = fixture.Link.Sent.Where(m => m.Type == NetMsg.Buildings)
                .Sum(m => NetCmd.DecBuildings(m.Payload).Count(op => op.Key == "loading-house"));
            check("Player vision transport: city-loading broadcasts cannot consume the subsequent complete building baseline",
                count == 1 && fixture.Session.WorldSynchronized, "baseline building creates=" + count);
            NetMessage sight = fixture.Link.Sent.LastOrDefault(m => m.Type == NetMsg.SightState);
            check("Player vision transport: a repeated baseline keeps the same connection's sight revision increasing",
                sight != null && new NetReader(sight.Payload).I32() > previous,
                "previous=" + previous + " next=" + (sight == null ? -1 : new NetReader(sight.Payload).I32()));
        }
    }

    private static NetMessage MovementFrame(byte type, int tick, int id, float x, byte count = 1)
    {
        var writer = new NetWriter().I32(tick).Var(1).I32(id).U8(0)
            .I32(NetFixed.FromMeters(x)).I32(0).U8(count);
        if (type == NetMsg.Delta) writer.Var(0);
        return new NetMessage(type, writer.Build());
    }

    private static void RepeatedBaselineMovement(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            NetCoop.NoteSquadOwner(501, "p1");
            var reveal = NetVision.RevealMovement("p1", new List<GroupState> {
                new GroupState { Id="owned", Owner="p1", Handle=501, X=900, Members=4 },
                new GroupState { Id="crowd", Handle=502, X=10, Members=300 },
                new GroupState { Id="gone", Handle=503, X=12, Members=0 },
                new GroupState { Id="distant", Handle=504, X=900, Members=5 } });
            var visible = new NetDelta();
            if (reveal != null) { fixture.Session.SendTo(reveal); visible.ApplyDelta(fixture.Link.Sent.Last()); }
            check("Player vision transport: reveal preserves squad counts, saturates large swarms and omits empty and unseen groups",
                visible.KnownIds.Count() == 2 && visible.KindOf(501) == 0 && visible.CountOf(501) == 4
                    && visible.KindOf(502) == 1 && visible.CountOf(502) == 255,
                "revealed=" + string.Join(",", visible.KnownIds));
            var receiver = new NetDelta();
            fixture.Link.Sent.Clear();
            fixture.Session.SendTo(MovementFrame(NetMsg.Delta, 100, 401, 10f));
            receiver.ApplyDelta(fixture.Link.Sent.Single());
            fixture.Link.Sent.Clear();
            fixture.Session.BeginBaseline(BaselineFrames(MovementFrame(NetMsg.Snapshot, 1, 402, 20f)));
            for (int i = 0; i < 20 && fixture.Session.SendingBaseline; i++) fixture.Session.Tick(0f);
            receiver.ApplySnapshot(fixture.Link.Sent.Single(m => m.Type == NetMsg.Snapshot));
            float x, z;
            check("Player vision transport: a repeated baseline replaces prior movement tracks despite a lower source tick",
                receiver.KnownIds.SequenceEqual(new[] { 402 }) && receiver.TryRender(402, 0f, out x, out z) && x == 20f,
                "received IDs=" + string.Join(",", receiver.KnownIds));
            fixture.Link.Sent.Clear();
            fixture.Session.SendTo(MovementFrame(NetMsg.Delta, 2, 402, 25f, 3));
            receiver.ApplyDelta(fixture.Link.Sent.Single());
            check("Player vision transport: movement after a repeated baseline advances the actual receiver",
                receiver.CountOf(402) == 3,
                "newest count=" + receiver.CountOf(402));

            fixture.Session.SendTo(MovementFrame(NetMsg.Delta, int.MaxValue, 402, 25f));
            var nextLink = new Link();
            using (var next = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true })
            {
                next.HostOn(nextLink, 0);
                typeof(NetSession).GetField("_phase", Instance).SetValue(next, NetPhase.Active);
                NetRoom.Add("p1", next); nextLink.Sent.Clear();
                next.BeginBaseline(BaselineFrames(MovementFrame(NetMsg.Snapshot, 1, 403, 10f)));
                for (int i = 0; i < 20 && next.SendingBaseline; i++) next.Tick(0f);
                var replacement = new NetDelta();
                replacement.ApplySnapshot(nextLink.Sent.Single(m => m.Type == NetMsg.Snapshot));
                nextLink.Sent.Clear(); next.SendTo(MovementFrame(NetMsg.Delta, 2, 403, 15f, 4));
                foreach (NetMessage frame in nextLink.Sent) replacement.ApplyDelta(frame);
                check("Player vision transport: a replacement connection cannot inherit the old movement sequence exhaustion",
                    replacement.CountOf(403) == 4,
                    "replacement count=" + replacement.CountOf(403));
            }
        }
    }
    private static void PrefilteredWave(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            var wave = new WaveState { Id = "vision-double-filter" };
            wave.Groups.Add(new WaveGroup { HostGroupId = "hidden-survivor", Draft = "inf_human", Members = 4, X = 10f });
            wave.Groups.Add(new WaveGroup { HostGroupId = "visible-survivor", Draft = "inf_human", Members = 3, X = 20f });
            fixture.Session.SendTo(NetCmd.EncWave(NetVision.WaveFor("p1", wave)));
            wave.Groups[0].X = 500f; fixture.Link.Sent.Clear();
            WaveState projection = NetVision.WaveFor("p1", wave);
            fixture.Session.SendTo(NetCmd.EncWave(projection));
            WaveState delivered = NetCmd.DecWave(fixture.Link.Sent.Last(m => m.Type == NetMsg.Wave).Payload);
            check("Player vision boundary: prefiltered wave survives the actual SendTo filter without false death",
                delivered.Partial && delivered.Groups.Count == 1 && delivered.Groups[0].HostGroupId == "visible-survivor"
                    && delivered.Retired.Count == 0, "retired=" + string.Join(",", delivered.Retired));
            wave.Groups.RemoveAt(0); fixture.Link.Sent.Clear();
            fixture.Session.SendTo(NetCmd.EncWave(NetVision.WaveFor("p1", wave)));
            delivered = NetCmd.DecWave(fixture.Link.Sent.Last(m => m.Type == NetMsg.Wave).Payload);
            check("Player vision boundary: a previously hidden survivor later receives one authoritative retirement",
                delivered.Retired.SequenceEqual(new[] { "hidden-survivor" }), "retired=" + string.Join(",", delivered.Retired));
        }
    }
    private static void DestroyedCharacter(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var group = new Group { Id = "known-group" }; group.transform.position = new Vector3(10, 0, 0);
            var person = new Person("known-resident"); group.Add(person);
            Set(typeof(NetUnits), "_bound", true);
            var index = (IDictionary)Field(typeof(NetUnits), "Index"); index[person.Identity] = person;
            NetVision.FilterFor("p1", NetCmd.EncUnits(new List<UnitState> { new UnitState { Id = person.Identity, Owner = "p1", X = 10f } }));
            UnityEngine.Object.Destroy(person);
            NetMessage terminal = NetVision.FilterFor("p1", NetCmd.EncCombat(new List<CombatState> {
                new CombatState { Id = "known-resident", Hp01 = 0f, Dead = true },
                new CombatState { Id = "never-seen-resident", Hp01 = 0f, Dead = true } }));
            check("Player vision boundary: destroyed known characters receive death while unknown deaths remain private",
                NetCmd.DecCombat(terminal.Payload).Select(c => c.Id).SequenceEqual(new[] { "known-resident" }),
                "delivered=" + string.Join(",", NetCmd.DecCombat(terminal.Payload).Select(c => c.Id)));
            NetVision.ResetPeer("p1");
            terminal = NetVision.FilterFor("p1", NetCmd.EncCombat(new List<CombatState> { new CombatState { Id = "known-resident", Dead = true } }));
            check("Player vision boundary: a new peer cannot inherit a former peer's known character identities",
                NetCmd.DecCombat(terminal.Payload).Count == 0, "peer reset clears recipient knowledge");
            index.Clear();
        }
    }
    private static void Diplomacy(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            NetPact.TryOfferAlliance("p0", "p1"); NetPact.TryOfferAlliance("p2", "p3");
            NetCmd.RoomState state = Roster("p1");
            check("Player vision boundary: directed alliance offers reach their participant and exclude unrelated offers",
                state.AllianceOffers.SequenceEqual(new[] { "p0>p1" }), "offers=" + string.Join(",", state.AllianceOffers));
            NetPact.TryAcceptAlliance("p1", "p0"); NetPact.TryOfferAlliance("p1", "p2"); NetPact.TryAcceptAlliance("p2", "p1");
            NetPact.SetTruce("p2", "p3", false); state = Roster("p0");
            NetPact.ImportPairs(state.Pacts); NetPact.ImportAlliances(state.Alliances, state.AllianceOffers);
            check("Player vision boundary: the recipient retains transitive allies and wars inherited through them",
                NetPact.AreAllied("p0", "p2") && NetPact.CanFight("p0", "p3"),
                "allied=" + NetPact.AreAllied("p0", "p2") + " war=" + NetPact.CanFight("p0", "p3"));
        }
    }
    private static NetCmd.RoomState Roster(string owner)
    { return NetCmd.DecRoster(NetVision.FilterFor(owner, NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs())).Payload); }
    private static void Buildings(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            NetCoop.RegisterControlledStructure("own-remote", "p1", 500f, 0f, null);
            var state = new WorldBuilding { Key = "own-remote", X = 500f };
            NetMessage live = NetVision.FilterFor("p1", NetCmd.EncBuildings(new List<BuildingOp> {
                new BuildingOp { Op = BuildingOp.OpCreate, Key = state.Key, X = state.X, DraftId = "warehouse" } }));
            check("Player vision boundary: owned remote buildings use one rule in baseline and live create",
                NetVision.VisibleBuilding("p1", state, null) && NetCmd.DecBuildings(live.Payload).Count == 1,
                "baseline and live create both retain ownership");
        }
    }
    private static void Presentation(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var group = new Group { Id = "presentation" }; group.transform.position = new Vector3(500, 0, 0);
            var original = new Person("original"); group.Add(original); NetVision.PresentGroup(group);
            Person.ViewReads = 0;
            for (int i = 0; i < 20; i++) NetVision.Tick(.1f);
            check("Player vision boundary: stable hidden groups do not reopen member models on every sight tick",
                Person.ViewReads == 0 && original.gameObject.activeSelf && !original.ModelActive,
                "View reads=" + Person.ViewReads);
            original.EnableObjectAndRenderer();
            check("Player vision boundary: native renderer enable cannot expose a hidden group or disable its simulation root",
                !original.ModelActive && original.gameObject.activeSelf, "native character root remains active");
            var added = new Person("added"); group.Add(added); NetVision.Tick(.1f);
            var swapped = new Person("swapped"); group.Swap(0, swapped); NetVision.Tick(.1f);
            check("Player vision boundary: native count and same-count swap events hide newly attached member models",
                !added.ModelActive && !swapped.ModelActive, "member invalidation follows native events");
            group.Show();
            check("Player vision boundary: native group Show cannot bypass recipient visibility",
                !added.ModelActive && !swapped.ModelActive && group.NativeVisible && !group.Pointer.Shown,
                "native visibility remains authoritative for simulation");
            added.Inside = true; group.transform.position = new Vector3(10, 0, 0); NetVision.Tick(.1f);
            check("Player vision boundary: reentering sight restores outdoor members while indoor members remain hidden",
                swapped.ModelActive && !added.ModelActive && group.Pointer.Shown, "indoor native presentation is preserved");
        }
    }
    private static void ConnectedPopulation(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            var controller = new Controller();
            for (int g = 0; g < 100; g++)
            {
                var group = new Group { Id = "scale-" + g }; group.transform.position = new Vector3(500 + g, 0, 0);
                for (int p = 0; p < 200; p++) group.Add(new Person("scale-" + g + "-" + p));
                controller.Groups.Add(group); NetCoop.NoteSquadOwner(NetHost.HandleOf(group), "p2"); NetVision.PresentGroup(group);
            }
            fixture.Bind(controller); NetVision.Tick(.1f); fixture.Link.Sent.Clear();
            Person.IdentityReads = Person.ViewReads = 0;
            long allocated = GC.GetAllocatedBytesForCurrentThread(); var timer = Stopwatch.StartNew();
            for (int tick = 0; tick < 120; tick++) NetVision.Tick(.1f);
            timer.Stop(); allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            check("Player vision boundary: a connected sight poll does not expand stable hidden population identities or models",
                Person.IdentityReads == 0 && Person.ViewReads == 0 && allocated < 2000000,
                "groups=100 members=20000 ticks=120 Id reads=" + Person.IdentityReads + " View reads=" + Person.ViewReads
                    + " allocatedBytes=" + allocated + " elapsedMs=" + timer.Elapsed.TotalMilliseconds.ToString("F3"));
            // One ordinary sight pass at 136 ms leaves enough of the next interval
            // that a newly visible group should be sent by the 205 ms frame.
            NetVision.Tick(.064f); NetVision.Tick(.072f);
            controller.Squads.Add(controller.Groups[0]);
            controller.Groups[0].transform.position = new Vector3(10, 0, 0); NetVision.Tick(.069f);
            NetMessage revealed = fixture.Link.Sent.LastOrDefault(m => m.Type == NetMsg.SightState);
            var sight = revealed == null ? null : new NetReader(revealed.Payload);
            int revision = sight == null ? 0 : sight.I32(), count = sight == null ? 0 : sight.U16();
            string visible = count == 1 ? sight.Text() : null;
            check("Player vision boundary: lightweight connected polling still sends newly visible group identity",
                revision > 0 && count == 1 && visible == "scale-0" && !sight.HasMore(),
                "visible=" + visible + " count=" + count + " shared controller entries are deduplicated");
        }
    }

    private static void GroupRosterScale(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var controller = new Controller();
            for (int g = 0; g < 100; g++)
            {
                var group = new Group { Id = "membership-scale-" + g };
                group.transform.position = new Vector3(g, 0f, 0f);
                for (int p = 0; p < 200; p++) group.Add(new Person("membership-" + g + "-" + p));
                controller.Groups.Add(group);
            }
            fixture.Bind(controller); Time.unscaledTime = 100f;
            MethodInfo describe=typeof(NetGroups).GetMethod("Describe",Hidden,null,new[]{typeof(object)},null);
            int baselineGroups=0;foreach(Group group in controller.Groups)if(describe.Invoke(null,new object[]{group}) is GroupState)baselineGroups++;
            check("Group sync scale: fixture builds the native group membership baseline",
                baselineGroups == 100, "groups=" + baselineGroups);
            int initial=0;foreach(Group group in controller.Groups)if(describe.Invoke(null,new object[]{group}) is GroupState)initial++;
            Group.CharacterListReads = Person.IdentityReads = 0;
            for (int tick = 0; tick < 5; tick++)
            { Time.unscaledTime += 1f / 30f; foreach(Group group in controller.Groups)describe.Invoke(null,new object[]{group}); }
            check("Group sync scale: stable 20,000-member membership is not re-enumerated at 30 Hz",
                initial==100&&Group.CharacterListReads == 0 && Person.IdentityReads == 0,
                "initialGroups="+initial+" groups=100 members=20000 stablePolls=5 groupLists=" + Group.CharacterListReads
                    + " personIds=" + Person.IdentityReads);

            Group groupToChange = controller.Groups[0];
            var replacement = new Person("membership-replacement");
            groupToChange.Swap(0, replacement);
            Group.CharacterListReads = Person.IdentityReads = 0;
            Time.unscaledTime += 1f / 30f;
            GroupState update=describe.Invoke(null,new object[]{groupToChange}) as GroupState;
            check("Group sync scale: a native same-count member swap refreshes that group on the next poll",
                update != null && update.CharacterIds.Contains("membership-replacement")
                    && Group.CharacterListReads == 1 && Person.IdentityReads == 200,
                "changed=" + (update != null) + " groupLists=" + Group.CharacterListReads
                    + " personIds=" + Person.IdentityReads);

            Group.CharacterListReads=Person.IdentityReads=0;
            List<GroupState> selected=NetGroups.CollectSelected(new HashSet<string>(StringComparer.Ordinal){"membership-scale-7"});
            check("Group sync scale: a single newly visible group baseline reads only that group's members",
                selected.Count==1&&selected[0].Id=="membership-scale-7"&&Group.CharacterListReads==1&&Person.IdentityReads==200,
                "selected="+selected.Count+" groupLists="+Group.CharacterListReads+" personIds="+Person.IdentityReads);
        }
    }

    private static void StructureVisibilityChanges(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture(true))
        {
            const string key = "scouted-workshop";
            NetCoop.RegisterControlledStructure(key, "p2", 250f, 0f, null);
            var eye = fixture.AddSensor("p1", 250f); eye.DetectionEnabled = false;
            var previous = NetVision.SendRevealStructuresBaseline;
            int reveals = 0;
            NetVision.SendRevealStructuresBaseline = (session, keys) => {
                if (!keys.Contains(key)) return;
                reveals++; NetVision.NoteStructure("p1", key);
                session.SendTo(NetCmd.EncBuildings(new List<BuildingOp> {
                    new BuildingOp { Op = BuildingOp.OpAdopted, Key = key, DraftId = "workshop", Partial = .5f } }));
            };
            try
            {
                fixture.Session.SendTo(NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs()));
                NetVision.Tick(.1f); fixture.Link.Sent.Clear();
                eye.DetectionEnabled = true; NetVision.Tick(.1f); NetVision.Tick(.1f);
                fixture.Session.SendTo(NetCmd.EncBuildings(new List<BuildingOp> {
                    new BuildingOp { Op = BuildingOp.OpAdopted, Key = key, DraftId = "workshop", Partial = 1f } }));
                eye.DetectionEnabled = false; NetVision.Tick(.1f);
                eye.DetectionEnabled = true; NetVision.Tick(.1f);
                var owners = fixture.Link.Sent.Where(m => m.Type == NetMsg.Roster)
                    .Select(m => NetCmd.DecRoster(m.Payload).Structures.ContainsKey(key)).ToList();
                var copies = fixture.Link.Sent.Where(m => m.Type == NetMsg.Buildings)
                    .SelectMany(m => NetCmd.DecBuildings(m.Payload)).ToList();
                check("Scouting refreshes ownership on entry, loss and return without steady-state repeats",
                    owners.SequenceEqual(new[] { true, false, true }) && reveals == 2,
                    "rosters=" + string.Join(",", owners) + " reveals=" + reveals);
                check("Scouting delivers the next adaptation of an already known building",
                    copies.Any(b => b.Key == key && b.Partial == 1f), "updates=" + copies.Count);
            }
            finally { NetVision.SendRevealStructuresBaseline = previous; }
        }
    }

    private static void VisibilityWithdrawal(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            NetVision.FilterFor("p1", NetCmd.EncGroups(new List<GroupState> {
                new GroupState { Id = "known", Members = 3, X = 15f } }));
            var gone = NetVision.FilterFor("p1", NetCmd.EncGroups(new List<GroupState> {
                new GroupState { Id = "known", X = 500f }, new GroupState { Id = "unknown", X = 500f } }));
            var retired = NetCmd.DecGroups(gone.Payload);
            check("Scouting retires a previously reported group outside sight without its hidden coordinates",
                retired.Count == 1 && retired[0].Id == "known" && retired[0].Members == 0 && retired[0].X != 500f,
                "retired=" + retired.Count);
            Set(typeof(NetVision), "_hosting", (Func<bool>)(() => false));
            var icon = new MapIcon();
            var panel = new MapPanel { Structure = icon._structure };
            icon._structure.InfoPanelController.CurrentDisplayedPanel = panel;
            var shown = new NetCmd.RoomState(); shown.Structures[icon._structure.GetId()] = "p2";
            NetVision.ReceiveStructureRoster(shown); icon.RefreshState();
            NetVision.ReceiveStructureRoster(new NetCmd.RoomState()); icon.RefreshState();
            bool hidden = !icon.gameObject.activeSelf && panel.Closed;
            NetVision.ReceiveStructureRoster(shown);
            check("Scouting withdraws the native icon and its open panel, restoring only the icon on return",
                hidden && icon.gameObject.activeSelf && icon._structure.InfoPanelController.CurrentDisplayedPanel == null,
                "hidden=" + hidden + " panelClosed=" + panel.Closed);
        }
    }

    private static void ReconnectVisibility(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            Set(typeof(NetVision), "_hosting", (Func<bool>)(() => false));
            var icon = new MapIcon();
            var panel = new MapPanel { Structure = icon._structure };
            icon._structure.InfoPanelController.CurrentDisplayedPanel = panel;
            var shown = new NetCmd.RoomState(); shown.Structures[icon._structure.GetId()] = "p2";
            NetVision.ReceiveStructureRoster(shown); icon.RefreshState();
            var group = new Group { Id = "local-group" };
            NetVision.Receive(new NetMessage(NetMsg.SightState, new NetWriter().I32(8).U16(1).Text("host-group").Build()));
            NetVision.NoteGroup("host-group", group);
            object oldRecovery = Field(typeof(NetPatches), "_guestRecovery");
            try
            {
                Set(typeof(NetPatches), "_guestRecovery", true);
                typeof(NetPatches).GetMethod("ResetRoomTransient", Hidden).Invoke(null, new object[] { false });
                bool retained = NetVision.Visible(group) && icon.gameObject.activeSelf;
                NetVision.ReceiveStructureRoster(new NetCmd.RoomState());
                NetVision.Receive(new NetMessage(NetMsg.SightState, new NetWriter().I32(1).U16(0).Build()));
                check("Scouting reconnect: first new roster and sight retract stale native displays in the retained city",
                    retained && !group.Pointer.Shown && panel.Closed && !icon.gameObject.activeSelf,
                    "retained=" + retained + " pointer=" + group.Pointer.Shown + " closed=" + panel.Closed);
                Set(typeof(NetPatches), "_guestRecovery", false);
                typeof(NetPatches).GetMethod("ResetRoomTransient", Hidden).Invoke(null, new object[] { true });
                icon.RefreshState();
                check("Scouting reconnect: leaving the city releases previously hidden icons and pointers",
                    icon.gameObject.activeSelf && group.Pointer.Shown, "pointer=" + group.Pointer.Shown);
            }
            finally { Set(typeof(NetPatches), "_guestRecovery", oldRecovery); }
        }
    }

    private static void StructureRevealRouting(Action<string, bool, string> check)
    {
        using(var fixture=new Fixture(true))
        {
            NetCoop.RegisterControlledStructure("revealed-controlled-building","p2",10f,0f,null);
            Action<NetSession,HashSet<string>> previousGroups=NetVision.SendRevealBaseline;
            Action<NetSession,HashSet<string>> previousBuildings=NetVision.SendRevealStructuresBaseline;
            int groupCalls=0,buildingCalls=0;string key=null;
            NetVision.SendRevealBaseline=(session,ids)=>groupCalls++;
            NetVision.SendRevealStructuresBaseline=(session,ids)=>{buildingCalls++;key=ids.SingleOrDefault();};
            try
            {
                NetVision.Tick(.1f);
                check("Player vision: revealing a controlled building does not start a full population/group baseline",
                    groupCalls==0&&buildingCalls==1&&key=="revealed-controlled-building",
                    "groupCallbacks="+groupCalls+" buildingCallbacks="+buildingCalls+" key="+key);
            }
            finally { NetVision.SendRevealBaseline=previousGroups; NetVision.SendRevealStructuresBaseline=previousBuildings; }
        }
    }

    private static void YieldedMembershipChange(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var controller = new Controller();
            var group = new Group { Id = "yielded-membership" };
            for (int i = 0; i < 200; i++) group.Add(new Person("before-yield-" + i));
            controller.Groups.Add(group); fixture.Bind(controller);
            MethodInfo describe = typeof(NetGroups).GetMethod("Describe", Hidden, null, new[] { typeof(object) }, null);
            describe.Invoke(null, new object[] { group });
            using (IEnumerator<NetMessage> baseline = NetGroups.BaselineStream().GetEnumerator())
            {
                bool paused = baseline.MoveNext() && baseline.Current == null;
                group.Swap(0, new Person("changed-during-yield"));
                while (baseline.MoveNext()) { }
                GroupState updated = describe.Invoke(null, new object[] { group }) as GroupState;
                check("Group sync lifetime: membership changes during a yielded baseline remain dirty for the next poll",
                    paused && updated != null && updated.CharacterIds.Contains("changed-during-yield")
                        && !updated.CharacterIds.Contains("before-yield-0"),
                    "paused=" + paused + " changed=" + (updated != null && updated.CharacterIds.Contains("changed-during-yield")));
            }
        }
    }

    private static void YieldedNativeRetirement(Action<string, bool, string> check, bool destroy)
    {
        using (var fixture = new Fixture())
        {
            var controller = new Controller();
            var group = new Group { Id = "retired-during-yield" };
            for (int i = 0; i < 200; i++) group.Add(new Person("retiring-member-" + i));
            controller.Groups.Add(group);
            group.OnEmpty += retired => controller.Groups.Remove(retired);
            fixture.Bind(controller);
            NetGroups.Collect(true);
            using (IEnumerator<NetMessage> baseline = NetGroups.BaselineStream().GetEnumerator())
            {
                bool paused = baseline.MoveNext() && baseline.Current == null;
                group.Retire(destroy);
                NetGroups.Collect();
                while (baseline.MoveNext()) { }
                NetGroups.Collect();
                bool indexed = ((IDictionary)Field(typeof(NetGroups), "GroupsById")).Contains(group.Id);
                bool known = ((IDictionary)Field(typeof(NetGroups), "KnownGroups")).Contains(group.Id);
                bool watched = ((IDictionary)Field(typeof(NetGroups), "MembershipWatches")).Contains(group);
                int handle;
                check("Group sync lifetime: a native retirement during a yielded baseline stays retired "
                        + (destroy ? "after destruction" : "before deferred destruction"),
                    paused && controller.Groups.Count == 0 && !indexed && !known && !watched
                        && !NetHost.TryHandleOf(group, out handle),
                    "paused=" + paused + " alive=" + GameBridge.Alive(group) + " liveGroups=" + controller.Groups.Count
                        + " indexed=" + indexed + " known=" + known + " watched=" + watched);
            }
            if (!destroy) UnityEngine.Object.Destroy(group);
        }
    }
    private static void PartialMirror(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            NetVision.RemoveAll();
            var swarm = new Swarm(); var survivor = new Group { Id = "survivor" }; survivor.Add(new Person("survivor-person"));
            var removed = new Group { Id = "removed" }; removed.Add(new Person("removed-person"));
            removed.RefuseRetirement = true;
            swarm.Groups.Add(survivor); swarm.Groups.Add(removed);
            Type mirrorType = typeof(NetHorde).GetNestedType("MirrorWave", BindingFlags.NonPublic);
            object mirror = Activator.CreateInstance(mirrorType);
            mirrorType.GetField("Swarm").SetValue(mirror, swarm);
            var physical = (IDictionary)mirrorType.GetField("Physical").GetValue(mirror);
            physical["survivor"] = survivor; physical["removed"] = removed;
            ((IDictionary)Field(typeof(NetHorde), "Mirrors"))["partial"] = mirror;
            Set(typeof(NetHorde), "_swarmGroups", typeof(Swarm).GetProperty("Groups"));
            Set(typeof(NetHorde), "_swarmVirtualGroups", typeof(Swarm).GetProperty("VirtualGroups"));
            Set(typeof(NetHorde), "_groupChars", typeof(Group).GetProperty("Characters"));
            NetGroups.Register("survivor", survivor); NetGroups.Register("removed", removed);
            var partial = new WaveState { Id = "partial", Partial = true }; partial.Retired.Add("removed");
            NetHorde.ApplyWave(partial);
            check("Player vision boundary: partial retirement keeps a native group indexed while its death callback refuses",
                physical.Contains("removed") && removed.Characters.Count == 1
                    && ReferenceEquals(NetGroups.ByHostId("removed"), removed),
                "native callback refusal cannot discard the retry identity");
            removed.RefuseRetirement = false;
            NetHorde.ApplyPending();
            check("Player vision boundary: empty partial retirement retains the wave and hidden survivor for later updates",
                NetHorde.SeenWave("partial") && swarm.Groups.Count == 1 && survivor.Characters.Count == 1
                    && ReferenceEquals(NetGroups.ByHostId("survivor"), survivor),
                "seen=" + NetHorde.SeenWave("partial") + " survivors=" + swarm.Groups.Count);
        }
    }
}
