using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditPopulationScaleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    internal sealed class Person : UnityEngine.Object
    {
        internal static int IdReads;
        internal string StableId;
        public string Id { get { IdReads++; return StableId; } }
        public UnityEngine.Vector3 Position { get; set; }
        public object CharacterInfo { get { return new { Name = StableId }; } }
        public bool IsSoldier { get { return false; } }
    }
    internal sealed class Citizens
    {
        public List<Person> People { get; } = new List<Person>();
    }
    internal sealed class Members : IEnumerable
    {
        internal static int Visits;
        internal readonly List<Person> People = new List<Person>();
        public IEnumerator GetEnumerator()
        { foreach (Person person in People) { Visits++; yield return person; } }
    }
    internal sealed class Group
    {
        public Members Characters { get; } = new Members();
    }
    internal enum ResidentFraction { Player }
    internal enum ResidentType { Human }
    internal sealed class ColonyHealth { public float Hp { get { return 10f; } } }
    internal sealed class ColonyResident : UnityEngine.Object
    {
        public ColonyHealth Health { get; } = new ColonyHealth();
        public string Id { get; set; }
        public ResidentFraction Fraction { get { return ResidentFraction.Player; } }
        public ResidentType Type { get { return ResidentType.Human; } }
    }
    internal sealed class ColonyCitizens
    {
        private readonly List<ColonyResident> _people = new List<ColonyResident>();
        internal int Reads;
        public IEnumerable Citizens { get { Reads++; return _people; } }
        internal void Add(string id) { _people.Add(new ColonyResident { Id = id }); }
    }
    internal sealed class Enemies
    {
        public List<Group> Groups { get; } = new List<Group>();
    }
    private sealed class Fixture : IDisposable
    {
        internal readonly Citizens Residents = new Citizens();
        internal readonly Enemies Hostiles = new Enemies();
        private readonly float _time = UnityEngine.Time.unscaledTime;
        private readonly int _max = NetUnits.MaxPerTick;
        private readonly Dictionary<string, Type> _types;
        private readonly Dictionary<string, Type> _savedTypes;
        private readonly Dictionary<Type, object> _resolved;
        private readonly Dictionary<Type, object> _savedResolved;
        private readonly Dictionary<Type, float> _at;
        private readonly Dictionary<Type, float> _savedAt;
        private readonly object _assemblyCount;
        private readonly Dictionary<FieldInfo, object> _unitFields = new Dictionary<FieldInfo, object>();
        internal Fixture(int residents, int enemies)
        {
            foreach (FieldInfo field in typeof(NetUnits).GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) _unitFields[field] = field.GetValue(null);
            _types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            _savedTypes = new Dictionary<string, Type>(_types);
            _resolved = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
            _savedResolved = new Dictionary<Type, object>(_resolved);
            _at = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
            _savedAt = new Dictionary<Type, float>(_at);
            _assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
            NetUnits.Unbind();
            Set("_bound", true); Set("_characterType", typeof(Person));
            Set("_id", typeof(Person).GetProperty("Id"));
            Set("_position", typeof(Person).GetProperty("Position")); Set("_transform", null);
            Set("_citizens", typeof(Citizens).GetProperty("People")); Set("_workers", null);
            Set("_enemyGroupsControllerType", typeof(Enemies));
            Set("_enemyGroups", typeof(Enemies).GetProperty("Groups"));
            Set("_groupType", typeof(Group)); Set("_groupCharacters", typeof(Group).GetProperty("Characters"));
            _types["Controllers.CharacterLogic.CitizensController"] = typeof(Citizens);
            _types["Gameplay.Units.Enemy.GroupsController"] = typeof(Enemies);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            for (int i = 0; i < residents; i++) Residents.People.Add(NewPerson("citizen-" + i));
            var group = new Group(); Hostiles.Groups.Add(group);
            for (int i = 0; i < enemies; i++) group.Characters.People.Add(NewPerson("infected-" + i));
            NetUnits.MaxPerTick = 400; Advance(100f); ResetCounters();
        }
        internal static Person NewPerson(string id)
        { return new Person { StableId = id, Position = new UnityEngine.Vector3(4f, 0f, 9f) }; }
        internal void Advance(float time)
        {
            UnityEngine.Time.unscaledTime = time;
            _resolved[typeof(Citizens)] = Residents; _at[typeof(Citizens)] = time;
            _resolved[typeof(Enemies)] = Hostiles; _at[typeof(Enemies)] = time;
        }
        internal void DuplicateWorkerSource()
        {
            Set("_workers", typeof(Citizens).GetProperty("People"));
            _types["Gameplay.Units.Player.Workers.WorkersController"] = typeof(Citizens);
        }
        internal static void ResetCounters() { Person.IdReads = 0; Members.Visits = 0; }
        private static void Set(string name, object value) { typeof(NetUnits).GetField(name, Hidden).SetValue(null, value); }
        public void Dispose()
        {
            NetUnits.Unbind(); NetUnits.MaxPerTick = _max; UnityEngine.Time.unscaledTime = _time;
            foreach (var field in _unitFields) field.Key.SetValue(null, field.Value);
            _types.Clear(); foreach (var pair in _savedTypes) _types[pair.Key] = pair.Value;
            _resolved.Clear(); foreach (var pair in _savedResolved) _resolved[pair.Key] = pair.Value;
            _at.Clear(); foreach (var pair in _savedAt) _at[pair.Key] = pair.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, _assemblyCount);
        }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        Newtonsoft.Json.JsonConvert.SerializeObject(new { Name = "warmup" });
        BaselineHasBoundedPreparation(check, 1000);
        BaselineHasBoundedPreparation(check, 8000);
        NormalRefreshReadsOnlyItsWindow(check);
        DestroyedCachedCitizenIsNotTransmitted(check);
        RosterReplacementAndFairness(check);
        BaselineSnapshotSurvivesInterleaving(check);
        ColonyPopulationReadsAreBounded(check);
    }

    private static void ColonyPopulationReadsAreBounded(Action<string, bool, string> check)
    {
        FieldInfo citizensField = typeof(GameBridge).GetField("_citizens", Hidden);
        object oldCitizens = citizensField.GetValue(null);
        float oldTime = UnityEngine.Time.unscaledTime;
        NetPopulation.SaveData oldPopulation = NetPopulation.Export();
        try
        {
            NetPopulation.Reset();
            var people = new ColonyCitizens();
            for (int i = 0; i < 1000; i++) people.Add("colony-resident-" + i);
            GameBridge.CaptureCitizens(people);
            UnityEngine.Time.unscaledTime = 100f;

            Dictionary<string, int> first = GameplayColonies.Population();
            List<string> firstOwners = GameplayColonies.Owners();
            Dictionary<string, int> repeated = GameplayColonies.Population();
            List<string> repeatedOwners = GameplayColonies.Owners();
            check("Gameplay colonies: repeated population and owner reads reuse the same 1000-person scan",
                first.ContainsKey(GameplayColonies.HostOwner) && first[GameplayColonies.HostOwner] == 1000
                    && repeated[GameplayColonies.HostOwner] == 1000 && firstOwners.Contains(GameplayColonies.HostOwner)
                    && repeatedOwners.Contains(GameplayColonies.HostOwner) && people.Reads == 1,
                "citizensEnumerations=" + people.Reads + " population=" + repeated[GameplayColonies.HostOwner]);

            people.Add("colony-resident-late");
            Dictionary<string, int> withinTtl = GameplayColonies.Population();
            UnityEngine.Time.unscaledTime += 0.51f;
            Dictionary<string, int> afterTtl = GameplayColonies.Population();
            check("Gameplay colonies: untracked population changes refresh within the bounded cache interval",
                withinTtl[GameplayColonies.HostOwner] == 1000
                    && afterTtl[GameplayColonies.HostOwner] == 1001 && people.Reads == 2,
                "withinTtl=" + withinTtl[GameplayColonies.HostOwner]
                    + " afterTtl=" + afterTtl[GameplayColonies.HostOwner] + " enumerations=" + people.Reads);

            var replacement = new ColonyCitizens();
            replacement.Add("replacement-resident");
            GameBridge.CaptureCitizens(replacement);
            Dictionary<string, int> switched = GameplayColonies.Population();
            check("Gameplay colonies: replacing the captured citizen controller invalidates immediately",
                switched[GameplayColonies.HostOwner] == 1 && replacement.Reads == 1,
                "population=" + switched[GameplayColonies.HostOwner] + " replacementEnumerations=" + replacement.Reads);
            var seen = (List<object>)typeof(GameBridge).GetField("Seen", Hidden).GetValue(null);
            object[] savedSeen = seen.ToArray();
            try
            {
                GameBridge.Track(new ColonyResident { Id = "no-longer-resident" });
                GameBridge.CaptureCitizens(new ColonyCitizens());
                int count = GameBridge.PlayerCitizenCount();
                int listed = GameBridge.PlayerCitizens().Count;
                check("Gameplay colonies: an empty live roster does not resurrect tracked residents",
                    count == 0 && listed == 0 && GameplayColonies.Population().Count == 0,
                    "count=" + count + " listed=" + listed);
            }
            finally { seen.Clear(); seen.AddRange(savedSeen); }
        }
        finally
        {
            NetPopulation.Import(oldPopulation);
            citizensField.SetValue(null, oldCitizens);
            UnityEngine.Time.unscaledTime = oldTime;
            GameplayColonies.InvalidatePopulation();
        }
    }

    private static void BaselineHasBoundedPreparation(Action<string, bool, string> check, int size)
    {
        using (var world = new Fixture(size, size))
        {
            NetUnits.Collect(); Fixture.ResetCounters();
            var watch = Stopwatch.StartNew();
            var stream = NetUnits.BaselineStream().GetEnumerator();
            bool first = stream.MoveNext(); watch.Stop();
            int firstReads = Person.IdReads, firstEnemyVisits = Members.Visits;
            var received = new HashSet<string>(StringComparer.Ordinal);
            int maxReads = 0, turns = 0;
            do
            {
                if (stream.Current != null) foreach (UnitState state in NetCmd.DecUnits(stream.Current.Payload)) received.Add(state.Id);
                Fixture.ResetCounters(); bool next = stream.MoveNext(); maxReads = Math.Max(maxReads, Person.IdReads); turns++;
                if (!next) break;
            } while (turns < size * 3);
            stream.Dispose();
            check("Population baseline: " + size + " residents yield before full-roster ID and horde work",
                first && firstReads <= 64 && firstEnemyVisits == 0 && maxReads <= 64,
                "firstIdReads=" + firstReads + " firstEnemyVisits=" + firstEnemyVisits + " maxLaterIdReads=" + maxReads + " firstMoveMs=" + watch.Elapsed.TotalMilliseconds.ToString("F3"));
            check("Population baseline: " + size + " residents all reach the real unit wire",
                received.Count == size, "uniqueWireResidents=" + received.Count + " turns=" + turns);
            using (var cancelled = NetUnits.BaselineStream().GetEnumerator()) cancelled.MoveNext();
            int afterCancel = 0;
            foreach (NetMessage message in NetUnits.BaselineStream()) if (message != null) afterCancel += NetCmd.DecUnits(message.Payload).Count;
            check("Population baseline: cancellation and a new private stream preserve all " + size + " residents",
                afterCancel == size, "wireResidentsAfterCancellation=" + afterCancel);
        }
    }

    private static void NormalRefreshReadsOnlyItsWindow(Action<string, bool, string> check)
    {
        using (var world = new Fixture(8000, 8000))
        {
            NetUnits.Collect(); world.Advance(100.6f); Fixture.ResetCounters();
            var watch = Stopwatch.StartNew(); NetUnits.Collect(); watch.Stop();
            check("Population normal poll: a due roster refresh does not reread 8000 stable IDs to prune sent state",
                Person.IdReads <= 800, "idReads=" + Person.IdReads + " enemyVisits=" + Members.Visits + " collectMs=" + watch.Elapsed.TotalMilliseconds.ToString("F3"));
            int combatCount = NetUnits.CombatRoster().Count;
            check("Population combat: the complete resident plus horde roster remains available",
                combatCount == 16000, "combatRoster=" + combatCount);
        }
    }

    private static void DestroyedCachedCitizenIsNotTransmitted(Action<string, bool, string> check)
    {
        using (var world = new Fixture(2, 0))
        {
            NetUnits.MaxPerTick = 1; NetUnits.Collect();
            UnityEngine.Object.Destroy(world.Residents.People[1]); world.Advance(100.1f);
            List<UnitState> sent = NetUnits.Collect();
            check("Population cached lifetime: a destroyed native wrapper never becomes a new position or spawn definition",
                sent.Count == 0, "sentDestroyedResidents=" + sent.Count);
        }
    }

    private static void RosterReplacementAndFairness(Action<string, bool, string> check)
    {
        using (var world = new Fixture(1000, 0))
        {
            var sent = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 3; i++) foreach (UnitState state in NetUnits.Collect()) sent.Add(state.Id);
            check("Population normal fairness: every resident is sent within three 400-person polls",
                sent.Count == 1000, "uniqueResidents=" + sent.Count);
            Person previous = world.Residents.People[0]; world.Residents.People.RemoveAt(0);
            world.Advance(100.6f); NetUnits.Collect();
            world.Residents.People.Insert(0, Fixture.NewPerson(previous.StableId)); world.Advance(101.2f);
            bool definition = false;
            for (int i = 0; i < 3; i++) foreach (UnitState state in NetUnits.Collect())
                if (state.Id == previous.StableId && !string.IsNullOrEmpty(state.Info)) definition = true;
            check("Population roster replacement: a departed identity receives a fresh definition when it returns",
                definition, "replacementDefinition=" + definition);
        }
    }

    private static void BaselineSnapshotSurvivesInterleaving(Action<string, bool, string> check)
    {
        using (var world = new Fixture(96, 96))
        {
            world.DuplicateWorkerSource();
            var original = new HashSet<string>(StringComparer.Ordinal);
            using (var first = NetUnits.BaselineStream().GetEnumerator())
            {
                first.MoveNext();
                if (first.Current != null) foreach (UnitState state in NetCmd.DecUnits(first.Current.Payload)) original.Add(state.Id);
                world.Residents.People.RemoveRange(0, 32);
                world.Residents.People.Add(Fixture.NewPerson("new-during-private-snapshot"));
                world.Advance(100.6f); NetUnits.Collect();
                int concurrent = 0;
                foreach (NetMessage message in NetUnits.BaselineStream())
                    if (message != null) concurrent += NetCmd.DecUnits(message.Payload).Count;
                while (first.MoveNext()) if (first.Current != null)
                    foreach (UnitState state in NetCmd.DecUnits(first.Current.Payload)) original.Add(state.Id);
                check("Population baseline: membership changes and concurrent normal/private reads preserve each captured roster",
                    original.Count == 96 && !original.Contains("new-during-private-snapshot") && concurrent == 65,
                    "firstUnique=" + original.Count + " concurrentWireResidents=" + concurrent);
            }
            Fixture.ResetCounters(); int snapshots = NetUnits.RosterRefreshes;
            foreach (NetMessage message in NetUnits.BaselineStream()) { }
            check("Population baseline: overlapping citizens and workers are deduplicated without refreshing shared combat caches",
                Person.IdReads == 130 && Members.Visits == 0 && NetUnits.RosterRefreshes == snapshots,
                "idReads=" + Person.IdReads + " enemyVisits=" + Members.Visits + " sharedRefreshDelta=" + (NetUnits.RosterRefreshes - snapshots));
        }
    }
}
