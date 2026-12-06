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
        public readonly Display gameObject = new Display();
        public Person Person;
        public object GetComponentInParent(Type type) { return type == typeof(Person) ? Person : null; }
        public void EnableRenderer()
        { if (NetVision.RendererPrefix(this)) gameObject.SetActive(true); }
    }
    public sealed class Person : UnityEngine.Object
    {
        public static int IdentityReads, ViewReads;
        public string Identity;
        private readonly Model _view;
        public Person(string id) { Identity = id; _view = new Model { Person = this }; }
        public string Id { get { IdentityReads++; return Identity; } }
        public Model View { get { ViewReads++; return _view; } }
        public Group IGroup { get; set; }
        public readonly Display gameObject = new Display();
        public Vector3 Position { get { return IGroup == null ? new Vector3() : IGroup.Position; } }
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
        public string Id { get; set; }
        public string Type { get { return "inf_human"; } }
        public string Fraction { get { return "Player"; } }
        public Vector3 Position { get { return transform.position; } }
        public List<Person> Characters { get; } = new List<Person>();
        public Pointer Pointer { get; } = new Pointer();
        public bool NativeVisible = true, RefuseRetirement;
        public event Action<int> CharactersNumberChanged;
        public event Action OnCharactersSwaped;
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
                NetRoom.Add("p1", Session);
            }
        }
        internal void AddSensor(string owner, float x)
        {
            Type type = typeof(NetVision).GetNestedType("Sensor", BindingFlags.NonPublic);
            object sensor = Activator.CreateInstance(type), eye = new Eye(), source = new object();
            _roots.Add(eye); _roots.Add(source);
            type.GetField("Eye").SetValue(sensor, new WeakReference(eye));
            type.GetField("Source").SetValue(sensor, new WeakReference(source));
            typeof(NetVision).GetMethod("IndexSensor", Hidden).Invoke(null, new object[] { sensor, owner, new Vector3(x, 0, 0), 50f });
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
                Person.IdentityReads == 0 && Person.ViewReads == 0,
                "groups=100 members=20000 ticks=120 Id reads=" + Person.IdentityReads + " View reads=" + Person.ViewReads
                    + " allocatedBytes=" + allocated + " elapsedMs=" + timer.Elapsed.TotalMilliseconds.ToString("F3"));
            controller.Squads.Add(controller.Groups[0]);
            controller.Groups[0].transform.position = new Vector3(10, 0, 0); NetVision.Tick(.1f);
            NetMessage revealed = fixture.Link.Sent.LastOrDefault(m => m.Type == NetMsg.SightState);
            var sight = revealed == null ? null : new NetReader(revealed.Payload);
            int revision = sight == null ? 0 : sight.I32(), count = sight == null ? 0 : sight.U16();
            string visible = count == 1 ? sight.Text() : null;
            check("Player vision boundary: lightweight connected polling still sends newly visible group identity",
                revision > 0 && count == 1 && visible == "scale-0" && !sight.HasMore(),
                "visible=" + visible + " count=" + count + " shared controller entries are deduplicated");
        }
    }
    private static void PartialMirror(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            NetVision.RemoveAll();
            var swarm = new Swarm(); var survivor = new Group { Id = "survivor" }; survivor.Add(new Person("survivor-person"));
            var removed = new Group { Id = "removed" }; removed.Add(new Person("removed-person"));
            swarm.Groups.Add(survivor); swarm.Groups.Add(removed);
            Type mirrorType = typeof(NetHorde).GetNestedType("MirrorWave", BindingFlags.NonPublic);
            object mirror = Activator.CreateInstance(mirrorType);
            mirrorType.GetField("Swarm").SetValue(mirror, swarm);
            var physical = (IDictionary)mirrorType.GetField("Physical").GetValue(mirror);
            physical["survivor"] = survivor; physical["removed"] = removed;
            ((IDictionary)Field(typeof(NetHorde), "Mirrors"))["partial"] = mirror;
            Set(typeof(NetHorde), "_swarmGroups", typeof(Swarm).GetProperty("Groups"));
            Set(typeof(NetHorde), "_swarmVirtualGroups", typeof(Swarm).GetProperty("VirtualGroups"));
            NetGroups.Register("survivor", survivor); NetGroups.Register("removed", removed);
            var partial = new WaveState { Id = "partial", Partial = true }; partial.Retired.Add("removed");
            NetHorde.ApplyWave(partial);
            check("Player vision boundary: empty partial retirement retains the wave and hidden survivor for later updates",
                NetHorde.SeenWave("partial") && swarm.Groups.Count == 1 && survivor.Characters.Count == 1
                    && ReferenceEquals(NetGroups.ByHostId("survivor"), survivor),
                "seen=" + NetHorde.SeenWave("partial") + " survivors=" + swarm.Groups.Count);
        }
    }
}
