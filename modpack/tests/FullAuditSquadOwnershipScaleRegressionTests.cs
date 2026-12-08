using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditSquadOwnershipScaleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    public sealed class Person
    {
        public static int IdReads;
        public string StableId;
        public string Id { get { IdReads++; return StableId; } }
    }
    public sealed class Members : List<Person>, IEnumerable
    {
        public static int Visits;
        IEnumerator IEnumerable.GetEnumerator()
        { foreach (Person person in this) { Visits++; yield return person; } }
    }
    public sealed class Squad : Gameplay.Units.Group
    {
        public Members Characters { get; } = new Members();
        public event Action<int> CharactersNumberChanged;
        public event Action OnCharactersSwaped;
        public int Subscribers { get { return CharactersNumberChanged == null ? 0 : CharactersNumberChanged.GetInvocationList().Length; } }
        public void Replace(Person person)
        {
            Characters.Clear(); Characters.Add(person);
            CharactersNumberChanged?.Invoke(Characters.Count);
        }
        public void Add(Person person)
        { Characters.Add(person); CharactersNumberChanged?.Invoke(Characters.Count); }
        public void Swap() { OnCharactersSwaped?.Invoke(); }
    }
    public sealed class LegacySquad : Gameplay.Units.Group
    { public Members Characters { get; } = new Members(); }
    public sealed class ReflectionTarget
    { public string Name { get { return "stable-reflection-value"; } } }
    private sealed class Fixture : IDisposable
    {
        private readonly UnityEngine.Object[] _scenes;
        private readonly bool _hadScenes;
        private readonly NetPopulation.SaveData _population = NetPopulation.Export();
        private readonly Dictionary<FieldInfo, object> _host = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<IDictionary, Hashtable> _tables = new Dictionary<IDictionary, Hashtable>();
        private readonly Dictionary<object, int[]> _colonySquads = new Dictionary<object, int[]>();
        private readonly float _wall = UnityEngine.Time.unscaledTime;
        private readonly string _owner = NetCoop.CurrentOwner;
        internal readonly Gameplay.Units.SquadsController Controller = new Gameplay.Units.SquadsController();
        internal Fixture()
        {
            Newtonsoft.Json.JsonConvert.SerializeObject(new { Warmup = true });
            foreach (FieldInfo field in typeof(NetHost).GetFields(Hidden | BindingFlags.Public))
            {
                if (!field.IsInitOnly && !field.IsLiteral) _host[field] = field.GetValue(null);
                IDictionary table = field.GetValue(null) as IDictionary;
                if (table != null && (field.Name == "Handles" || field.Name == "ByHandle")) _tables[table] = new Hashtable(table);
            }
            foreach (string name in new[] { "SquadOwner", "Colonies" })
            {
                var table = (IDictionary)typeof(NetCoop).GetField(name, Hidden).GetValue(null);
                _tables[table] = new Hashtable(table);
                if (name == "Colonies") foreach (object colony in table.Values)
                    _colonySquads[colony] = ((List<int>)colony.GetType().GetField("SquadHandles").GetValue(colony)).ToArray();
                table.Clear();
            }
            NetHost.Unbind(); NetPopulation.Reset();
            _hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out _scenes);
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Gameplay.Units.SquadsController)] = Controller;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            UnityEngine.Time.unscaledTime = 700f; GameBridge.ClearResolveCache();
        }
        internal Squad NewSquad(string owner, int members, int index)
        {
            var squad = new Squad { Id = "squad-owner-scale-" + index, Type = "squad" };
            for (int i = 0; i < members; i++)
            {
                var person = NewPerson("person-" + index + "-" + i, owner); squad.Characters.Add(person);
            }
            Controller.StubSquads.Add(squad); return squad;
        }
        internal static Person NewPerson(string id, string owner)
        { var person = new Person { StableId = id }; if (owner != null) NetPopulation.Bind(person, owner); return person; }
        internal static void ResetCounters() { Person.IdReads = 0; Members.Visits = 0; }
        public void Dispose()
        {
            NetHost.Unbind(); NetPopulation.Import(_population);
            foreach (var table in _tables) { table.Key.Clear(); foreach (DictionaryEntry entry in table.Value) table.Key.Add(entry.Key, entry.Value); }
            foreach (var entry in _colonySquads)
            {
                var list = (List<int>)entry.Key.GetType().GetField("SquadHandles").GetValue(entry.Key);
                list.Clear(); list.AddRange(entry.Value);
            }
            foreach (var entry in _host) entry.Key.SetValue(null, entry.Value);
            NetCoop.Enter(_owner); UnityEngine.Time.unscaledTime = _wall;
            if (_hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = _scenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
        }
    }
    internal static void Run(Action<string, bool, string> check)
    {
        ReflectionMemberScale(check);
        StableScale(check, 1, 8, 0);
        StableScale(check, 4, 4, 0);
        StableScale(check, 8, 32, 0);
        StableScale(check, 32, 4, 1000);
        OwnershipChanges(check);
        Retirement(check);
        HandleRetirement(check);
        MissingMembershipEvents(check);
        GuestMirror(check);
    }
    private static void ReflectionMemberScale(Action<string, bool, string> check)
    {
        var target=new ReflectionTarget();
        for(int i=0;i<1000;i++)GameBridge.Member(target,"Name");
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        long before=GC.GetAllocatedBytesForCurrentThread();int reads=0;
        for(int i=0;i<10000;i++)if(Equals(GameBridge.Member(target,"Name"),"stable-reflection-value"))reads++;
        long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        check("Runtime reflection scale: repeated cached member reads avoid allocating lookup keys",
            reads==10000&&allocated<262144,
            "reads="+reads+" lookups=10000 allocatedBytes="+allocated);
    }
    private static void StableScale(Action<string, bool, string> check, int squadsPerSeat, int size, int civilians)
    {
        using (var world = new Fixture())
        {
            for (int seat = 0; seat < 8; seat++) for (int i = 0; i < squadsPerSeat; i++)
                world.NewSquad("p" + seat, size, seat * squadsPerSeat + i);
            for (int i = 0; i < civilians; i++) Fixture.NewPerson("civilian-" + i, "p0");
            Fixture.ResetCounters(); var watch = Stopwatch.StartNew(); NetHost.AttributePlayerSquads(); watch.Stop();
            int firstReads = Person.IdReads, firstVisits = Members.Visits; double firstMs = watch.Elapsed.TotalMilliseconds;
            Fixture.ResetCounters(); watch.Restart();
            for (int frame = 0; frame < 120; frame++) NetHost.AttributePlayerSquads();
            watch.Stop(); bool owners = true;
            for (int i = 0; i < world.Controller.StubSquads.Count; i++)
                owners &= NetCoop.OwnerOfSquad(NetHost.HandleOf(world.Controller.StubSquads[i])) == "p" + (i / squadsPerSeat);
            check("Squad ownership scale: eight seats x " + squadsPerSeat + " squads x " + size + " members avoid repeating stable member reads",
                owners && Person.IdReads == 0 && Members.Visits == 0,
                "civilians=" + civilians + " firstIdReads=" + firstReads + " firstMemberVisits=" + firstVisits + " firstMs=" + firstMs.ToString("F3")
                + " steady120IdReads=" + Person.IdReads + " steady120MemberVisits=" + Members.Visits + " steady120Ms=" + watch.Elapsed.TotalMilliseconds.ToString("F3"));
        }
    }
    private static void OwnershipChanges(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Squad squad = world.NewSquad("p1", 1, 0); NetHost.AttributePlayerSquads();
            int handle = NetHost.HandleOf(squad);
            Person replacement = Fixture.NewPerson("replacement", "p2");
            NetHost.AttributePlayerSquads(); squad.Replace(replacement); NetHost.AttributePlayerSquads();
            check("Squad ownership changes: replacing members at the same count changes command permission next call",
                NetCoop.OwnsSquad("p2", handle) && !NetCoop.OwnsSquad("p1", handle), NetCoop.OwnerOfSquad(handle));
            NetCoop.BindSquad(handle, "p0"); NetHost.AttributePlayerSquads();
            check("Squad ownership changes: stable person ownership repairs a reused incorrect wire handle",
                NetCoop.OwnerOfSquad(handle) == "p2" && !NetCoop.SquadsOf("p0").Contains(handle), NetCoop.OwnerOfSquad(handle));
            NetPopulation.Import(new NetPopulation.SaveData { People = new Dictionary<string, string> { { "replacement", "p3" } } });
            NetHost.AttributePlayerSquads();
            check("Squad ownership changes: same-size imported population corrects an unchanged native group next call",
                NetCoop.OwnerOfSquad(handle) == "p3", NetCoop.OwnerOfSquad(handle));
            Person unknown = Fixture.NewPerson("late-attribution", null); squad.Replace(unknown); NetHost.AttributePlayerSquads();
            NetPopulation.Bind(unknown, "p4"); NetHost.AttributePlayerSquads();
            check("Squad ownership changes: a late person Bind replaces the temporary group fallback next call",
                NetCoop.OwnerOfSquad(handle) == "p4", NetCoop.OwnerOfSquad(handle));
            squad.Add(Fixture.NewPerson("mixed-member", "p5")); NetHost.AttributePlayerSquads();
            check("Squad ownership changes: mixed resident owners preserve the prior group instead of stealing it",
                NetCoop.OwnerOfSquad(handle) == "p4", NetCoop.OwnerOfSquad(handle));
            squad.Replace(unknown); NetHost.AttributePlayerSquads();
            NetHost.Unbind(); NetPopulation.Import(new NetPopulation.SaveData { People = new Dictionary<string, string> { { "late-attribution", "p6" } } });
            NetHost.AttributePlayerSquads();
            check("Squad ownership changes: room rebind rechecks retained native objects and reused handles",
                NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)) == "p6", NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)));
        }
    }
    private static void Retirement(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Squad squad = world.NewSquad("p1", 1, 0); NetHost.AttributePlayerSquads();
            world.Controller.StubSquads.Clear(); NetHost.AttributePlayerSquads();
            check("Squad ownership lifetime: retired native groups release their member event subscription",
                squad.Subscribers == 0, "subscribers=" + squad.Subscribers);
            squad.Replace(Fixture.NewPerson("return-member", "p2"));
            world.Controller.StubSquads.Add(squad); NetHost.AttributePlayerSquads();
            check("Squad ownership lifetime: a reintroduced native group is attributed from its current members",
                NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)) == "p2", NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)));
            GameBridge.ClearResolveCache();
            UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            NetHost.AttributePlayerSquads();
            check("Squad ownership lifetime: leaving the native scene releases member subscriptions",
                squad.Subscribers == 0, "subscribers=" + squad.Subscribers);
            NetHost.Unbind();
            check("Squad ownership lifetime: unbind releases native event subscriptions", squad.Subscribers == 0, "subscribers=" + squad.Subscribers);
        }
    }
    private static void HandleRetirement(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Squad squad = world.NewSquad("p1", 1, 77);
            NetHost.AttributePlayerSquads();
            int handle = NetHost.HandleOf(squad);
            squad.Retire();
            int lookedUp;
            FieldInfo subscriptionsField=typeof(NetHost).GetField("RetirementSubscriptions",Hidden);
            var subscriptions=subscriptionsField==null?null:(IDictionary)subscriptionsField.GetValue(null);
            check("Squad ownership lifetime: retiring a native group releases both handle maps and its colony assignment",
                !NetHost.TryHandleOf(squad, out lookedUp) && lookedUp == 0
                    && NetHost.GroupByHandle(handle) == null && NetCoop.OwnerOfSquad(handle) == null
                    && !NetCoop.SquadsOf("p1").Contains(handle) && squad.Subscribers == 0
                    && subscriptions!=null&&!subscriptions.Contains(squad),
                "handle=" + handle + " remainingOwner=" + NetCoop.OwnerOfSquad(handle)
                    + " subscribers=" + squad.Subscribers);
        }
    }
    private static void MissingMembershipEvents(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            var squad = new LegacySquad { Id = "legacy-squad" };
            Person original = Fixture.NewPerson("legacy-first", "p1");
            Person replacement = Fixture.NewPerson("legacy-second", "p2");
            squad.Characters.Add(original); world.Controller.StubSquads.Add(squad);
            NetHost.AttributePlayerSquads(); squad.Characters[0] = replacement; NetHost.AttributePlayerSquads();
            check("Squad ownership compatibility: bindings without member events still detect same-count replacements",
                NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)) == "p2", NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)));
        }
    }
    private static void GuestMirror(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Squad squad = world.NewSquad("p1", 1, 0); NetHost.AttributePlayerSquads();
            squad.Replace(Fixture.NewPerson("mirror-replacement", "p2")); NetHost.AttributePlayerSquads();
            int handle = NetHost.HandleOf(squad);
            var fields = new Dictionary<FieldInfo, object>();
            foreach (FieldInfo field in typeof(NetGroups).GetFields(Hidden | BindingFlags.Public))
                if (!field.IsInitOnly && !field.IsLiteral) fields[field] = field.GetValue(null);
            var index = (IDictionary)typeof(NetGroups).GetField("Index", Hidden).GetValue(null);
            var savedIndex = new Hashtable(index);
            try
            {
                NetPeerRegistry.Reset(); NetPeerRegistry.Join("scale-host"); NetPeerRegistry.Join("scale-p1"); NetPeerRegistry.Join("scale-p2");
                var packet = NetCmd.EncGroups(new List<GroupState> { new GroupState { Id = squad.Id, Draft = "squad", Members = 1,
                    Handle = handle, Owner = NetCoop.OwnerOfSquad(handle), CharacterIds = new[] { "mirror-replacement" } } });
                var received = NetCmd.DecGroups(packet.Payload);
                typeof(NetGroups).GetField("_bound", Hidden).SetValue(null, true);
                index.Clear(); index[squad.Id] = squad;
                typeof(NetGroups).GetField("_characters", Hidden).SetValue(null, typeof(Squad).GetProperty("Characters"));
                NetCoop.NoteSquadOwner(handle, "p1"); NetGroups.Apply(received);
                check("Squad ownership guest: next group wire and Apply replace the mirrored command owner",
                    received.Count == 1 && received[0].Owner == "p2" && NetCoop.OwnsSquad("p2", handle) && !NetCoop.OwnsSquad("p1", handle),
                    "wireOwner=" + received[0].Owner + " mirrorOwner=" + NetCoop.OwnerOfSquad(handle));
            }
            finally
            {
                NetGroups.Reset(); index.Clear(); foreach (DictionaryEntry entry in savedIndex) index.Add(entry.Key, entry.Value);
                foreach (var entry in fields) entry.Key.SetValue(null, entry.Value); NetPeerRegistry.Reset();
            }
        }
    }
}
