using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditUnitRosterScaleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    public sealed class Person : UnityEngine.Object
    {
        public static int Hashes;
        public string Id { get; set; }
        public UnityEngine.Vector3 Position { get; set; }
        public override int GetHashCode() { Hashes++;return base.GetHashCode(); }
    }
    public sealed class Members : IReadOnlyList<Person>, IEnumerable
    {
        public static int Visits;
        public readonly List<Person> Values = new List<Person>();
        public Person this[int index] { get { return Values[index]; } }
        public int Count { get { return Values.Count; } }
        public IEnumerator<Person> GetEnumerator() { foreach (Person p in Values) { Visits++; yield return p; } }
        IEnumerator IEnumerable.GetEnumerator() { return GetEnumerator(); }
    }
    public class Group : UnityEngine.Object
    {
        public readonly Members Items = new Members();
        public IReadOnlyList<Person> Characters { get { return Items; } }
    }
    public sealed class EventGroup : Group
    {
        public event Action<int> CharactersNumberChanged;
        public event Action OnCharactersSwaped;
        public int Subscriptions { get { return (CharactersNumberChanged == null ? 0 : CharactersNumberChanged.GetInvocationList().Length)
            + (OnCharactersSwaped == null ? 0 : OnCharactersSwaped.GetInvocationList().Length); } }
        public void Add(Person p) { Items.Values.Add(p); CharactersNumberChanged?.Invoke(Items.Count); }
        public void Remove(Person p) { Items.Values.Remove(p); CharactersNumberChanged?.Invoke(Items.Count); }
        public void Swap() { Person first=Items.Values[0];Items.Values[0]=Items.Values[1];Items.Values[1]=first;OnCharactersSwaped?.Invoke(); }
    }
    public sealed class Residents
    { public readonly List<Person> People = new List<Person>(); public List<Person> Citizens { get { return People; } } public List<Person> Workers { get { return People; } } }
    public sealed class Enemies { public readonly List<Group> Items = new List<Group>(); public IReadOnlyList<Group> Groups { get { return Items; } } }
    public sealed class Squads { public readonly List<Group> Items = new List<Group>(); public IReadOnlyList<Group> SquadsList { get { return Items; } } }
    private sealed class World : IDisposable
    {
        internal readonly Residents People = new Residents();
        internal readonly Enemies Enemies = new Enemies();
        internal readonly Squads Squads = new Squads();
        private readonly Dictionary<FieldInfo, object> _state = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<string, Type> _types, _oldTypes;
        private readonly Dictionary<Type, object> _resolved, _oldResolved;
        private readonly Dictionary<Type, float> _at, _oldAt;
        private readonly object _assemblyCount;
        private readonly float _time = UnityEngine.Time.unscaledTime;
        internal World(int citizens = 0)
        {
            Newtonsoft.Json.JsonConvert.SerializeObject(new { Warmup=true });
            foreach(FieldInfo field in typeof(NetUnits).GetFields(Hidden|BindingFlags.Public))
                if(!field.IsLiteral&&!field.IsInitOnly)_state[field]=field.GetValue(null);
            _types=(Dictionary<string,Type>)typeof(ReflectionUtil).GetField("Resolved",Hidden).GetValue(null);_oldTypes=new Dictionary<string,Type>(_types);
            _resolved=(Dictionary<Type,object>)typeof(GameBridge).GetField("Resolved",Hidden).GetValue(null);_oldResolved=new Dictionary<Type,object>(_resolved);
            _at=(Dictionary<Type,float>)typeof(GameBridge).GetField("ResolvedAt",Hidden).GetValue(null);_oldAt=new Dictionary<Type,float>(_at);
            _assemblyCount=typeof(ReflectionUtil).GetField("_assemblyCount",Hidden).GetValue(null);
            NetUnits.Unbind();
            _types["Controllers.CharacterLogic.CitizensController"]=typeof(Residents);_types["Gameplay.Units.Player.Workers.WorkersController"]=typeof(Residents);
            _types["Gameplay.Units.Enemy.GroupsController"]=typeof(Enemies);_types["Gameplay.Units.SquadsController"]=typeof(Squads);
            typeof(ReflectionUtil).GetField("_assemblyCount",Hidden).SetValue(null,AppDomain.CurrentDomain.GetAssemblies().Length);
            Set("_bound",true);Set("_characterType",typeof(Person));Set("_id",typeof(Person).GetProperty("Id"));Set("_position",typeof(Person).GetProperty("Position"));Set("_transform",null);
            Set("_citizens",typeof(Residents).GetProperty("Citizens"));Set("_workers",typeof(Residents).GetProperty("Workers"));
            Set("_enemyGroupsControllerType",typeof(Enemies));Set("_enemyGroups",typeof(Enemies).GetProperty("Groups"));
            Set("_squadsControllerType",typeof(Squads));Set("_squads",typeof(Squads).GetProperty("SquadsList"));
            Set("_groupType",typeof(Group));Set("_groupCharacters",typeof(Group).GetProperty("Characters"));
            for(int i=0;i<citizens;i++)People.People.Add(new Person{Id="resident-"+i});Advance(300f);
        }
        internal void Advance(float now)
        { UnityEngine.Time.unscaledTime=now;_resolved[typeof(Residents)]=People;_resolved[typeof(Enemies)]=Enemies;_resolved[typeof(Squads)]=Squads;
          _at[typeof(Residents)]=now;_at[typeof(Enemies)]=now;_at[typeof(Squads)]=now; }
        internal EventGroup Horde(int size,int group)
        {var g=new EventGroup();for(int i=0;i<size;i++)g.Items.Values.Add(new Person{Id="infected-"+group+"-"+i});Enemies.Items.Add(g);return g;}
        public void Dispose()
        {NetUnits.Unbind();foreach(var p in _state)p.Key.SetValue(null,p.Value);_types.Clear();foreach(var p in _oldTypes)_types[p.Key]=p.Value;
         _resolved.Clear();foreach(var p in _oldResolved)_resolved[p.Key]=p.Value;_at.Clear();foreach(var p in _oldAt)_at[p.Key]=p.Value;
         typeof(ReflectionUtil).GetField("_assemblyCount",Hidden).SetValue(null,_assemblyCount);UnityEngine.Time.unscaledTime=_time;}
    }
    private static void Set(string name,object value){typeof(NetUnits).GetField(name,Hidden).SetValue(null,value);}
    internal static void Run(Action<string,bool,string> check)
    {
        ColdAndStable(check); Churn(check); Changes(check); SharedMembers(check); Legacy(check); Lifetime(check); StaleResidents(check);
    }
    private static void Churn(Action<string,bool,string> check)
    {
        using(var world=new World(1000))
        {
            var groups=new List<EventGroup>();
            for(int i=0;i<100;i++)groups.Add(world.Horde(200,i));
            NetUnits.CombatRoster();
            Members.Visits=0;Person.Hashes=0;long before=GC.GetAllocatedBytesForCurrentThread();var watch=Stopwatch.StartNew();
            Person reinforcement=null;int visible=0;
            for(int i=0;i<120;i++)
            {
                int groupIndex=i/3;EventGroup group=groups[groupIndex];int operation=i%3;
                if(operation==0){reinforcement=new Person{Id="churn-"+i};group.Add(reinforcement);}
                else if(operation==1)group.Remove(reinforcement);
                else group.Swap();
                world.Advance(300f+(i+1)*0.05f);
                List<object> roster=NetUnits.CombatRoster();
                int start=1000+groupIndex*200;
                bool current=roster.Count==(operation==0?21001:21000)
                    && ReferenceEquals(roster[start],group.Items.Values[0]);
                if(operation==0)current=current&&ReferenceEquals(roster[start+200],reinforcement);
                if(current)visible++;
            }
            watch.Stop();long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
            string detail="120 polls 1000 residents 100x200 infected one group add/remove/swap per poll; visible="+visible
                +" member visits="+Members.Visits+" identity hashes="+Person.Hashes+" bytes="+bytes+" ms="+watch.Elapsed.TotalMilliseconds.ToString("F3");
            check("Unit roster churn: every native group mutation is visible on the next combat poll",visible==120,detail);
            check("Unit roster churn: changing one group does not enumerate unrelated groups",Members.Visits<=24100,detail);
            check("Unit roster churn: combined-roster deduplication work stays bounded by changed group members",Person.Hashes<=150000,detail);
        }
    }
    private static void ColdAndStable(Action<string,bool,string> check)
    {
        using(var world=new World(1000))
        {
            for(int i=0;i<100;i++)world.Horde(200,i);
            Members.Visits=0;var watch=Stopwatch.StartNew();NetUnits.Roster();watch.Stop();
            check("Unit roster scale: position-only roster does not eagerly expand twenty thousand combat members",Members.Visits==0,"member visits="+Members.Visits+" ms="+watch.Elapsed.TotalMilliseconds.ToString("F3"));
            long coldBefore=GC.GetAllocatedBytesForCurrentThread();watch.Restart();int count=NetUnits.CombatRoster().Count;watch.Stop();
            long coldBytes=GC.GetAllocatedBytesForCurrentThread()-coldBefore;
            check("Unit roster scale: first combat request includes all residents and infected without citizen-worker duplicates",count==21000,
                "count="+count+" bytes="+coldBytes+" ms="+watch.Elapsed.TotalMilliseconds.ToString("F3"));
            Members.Visits=0;long before=GC.GetAllocatedBytesForCurrentThread();watch.Restart();
            for(int i=1;i<=120;i++){world.Advance(300f+i*0.05f);NetUnits.CombatRoster();}
            watch.Stop();long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
            check("Unit roster scale: six seconds of unchanged native groups do not enumerate their members again",Members.Visits==0&&NetUnits.CombatRoster().Count==21000,
                "120 polls 1000 residents 20000 infected; member visits="+Members.Visits+" bytes="+bytes+" ms="+watch.Elapsed.TotalMilliseconds.ToString("F3"));
        }
    }
    private static void Changes(Action<string,bool,string> check)
    {
        using(var world=new World(1))
        {
            EventGroup group=world.Horde(2,0);NetUnits.CombatRoster();
            var born=new Person{Id="reinforcement"};group.Add(born);
            check("Unit roster changes: native membership notification exposes reinforcement on the next combat poll",NetUnits.CombatRoster().Contains(born),"");
            group.Remove(born);check("Unit roster changes: removed member does not remain in the cached combat roster",!NetUnits.CombatRoster().Contains(born),"");
            group.Swap();var first=group.Items.Values[0];
            check("Unit roster changes: native swap notification refreshes the group order without dropping either member",ReferenceEquals(NetUnits.CombatRoster()[1],first)&&NetUnits.CombatRoster().Count==3,"");
            var replacement=new Person{Id="newborn"};world.People.People[0]=replacement;world.Advance(301f);
            check("Unit roster changes: same-count resident replacement changes the combined cache at the regular boundary",NetUnits.CombatRoster().Contains(replacement),"");
            EventGroup added=world.Horde(1,2);world.Advance(302f);check("Unit roster changes: a new native group is discovered within the existing bounded poll",NetUnits.CombatRoster().Contains(added.Items.Values[0]),"");
            world.Enemies.Items.Remove(added);world.Advance(303f);check("Unit roster changes: retired groups lose members and event subscriptions",!NetUnits.CombatRoster().Contains(added.Items.Values[0])&&added.Subscriptions==0,"subscriptions="+added.Subscriptions);
            var soldier=group.Items.Values[0];group.Remove(soldier);var squad=new EventGroup();squad.Items.Values.Add(soldier);world.Squads.Items.Add(squad);world.Advance(304f);
            check("Unit roster changes: transfer to player squad retains one native identity",NetUnits.CombatRoster().FindAll(p=>ReferenceEquals(p,soldier)).Count==1,"");
        }
    }
    private static void Legacy(Action<string,bool,string> check)
    {
        using(var world=new World())
        {
            var group=new Group();var first=new Person{Id="legacy-first"};group.Items.Values.Add(first);world.Enemies.Items.Add(group);NetUnits.CombatRoster();
            var second=new Person{Id="legacy-second"};group.Items.Values[0]=second;world.Advance(301f);
            check("Unit roster fallback: bindings without native events still poll same-count membership replacements",NetUnits.CombatRoster().Contains(second)&&!NetUnits.CombatRoster().Contains(first),"");
        }
    }
    private static void SharedMembers(Action<string,bool,string> check)
    {
        using(var world=new World(2))
        {
            EventGroup first=world.Horde(2,0),second=world.Horde(2,1);
            Person resident=world.People.People[0],shared=first.Items.Values[0],transferred=first.Items.Values[1];
            first.Items.Values.Insert(0,resident);second.Items.Values.Insert(0,shared);
            List<object> roster=NetUnits.CombatRoster();
            check("Unit roster deduplication: residents and transient shared group members appear once",roster.Count==6
                &&roster.FindAll(p=>ReferenceEquals(p,resident)).Count==1&&roster.FindAll(p=>ReferenceEquals(p,shared)).Count==1,"count="+roster.Count);
            first.Remove(shared);first.Remove(resident);
            roster=NetUnits.CombatRoster();
            check("Unit roster deduplication: removing an earlier source retains a member from its remaining source",roster.Count==6
                &&roster.Contains(shared)&&roster.Contains(resident),"count="+roster.Count);
            first.Remove(transferred);second.Add(transferred);roster=NetUnits.CombatRoster();
            check("Unit roster deduplication: same-poll transfer preserves one identity and current native group order",roster.Count==6
                &&roster.FindAll(p=>ReferenceEquals(p,transferred)).Count==1&&ReferenceEquals(roster[5],transferred),"count="+roster.Count);
        }
    }
    private static void Lifetime(Action<string,bool,string> check)
    {
        using(var world=new World(1))
        {
            EventGroup group=world.Horde(2,0);NetUnits.CombatRoster();
            check("Unit roster lifecycle: native membership tracking installs one count and one swap subscription",group.Subscriptions==2,"subscriptions="+group.Subscriptions);
            UnityEngine.Object.Destroy(group);world.Advance(301f);
            check("Unit roster lifecycle: destroyed groups retained by a native controller cannot retain combat members",NetUnits.CombatRoster().Count==1&&group.Subscriptions==0,"subscriptions="+group.Subscriptions);
            EventGroup alive=world.Horde(2,1);world.Advance(302f);NetUnits.CombatRoster();NetUnits.Unbind();
            check("Unit roster lifecycle: unbind releases all native membership handlers and combat references",alive.Subscriptions==0&&NetUnits.CombatRoster().Count==0,"subscriptions="+alive.Subscriptions);
        }
    }
    private static void StaleResidents(Action<string,bool,string> check)
    {
        using(var world=new World(2))
        {
            EventGroup alive=world.Horde(2,0);NetUnits.Roster();
            UnityEngine.Object.Destroy(world.People.People[0]);
            bool recovered=false;string detail="";
            try
            {
                int firstCount=NetUnits.CombatRoster().Count;
                alive.Swap();List<object> roster=NetUnits.CombatRoster();
                recovered=firstCount==3&&roster.Count==3&&ReferenceEquals(roster[1],alive.Items.Values[0]);
                detail="count="+roster.Count;
            }
            catch(Exception e){detail=e.GetType().Name+": "+e.Message;}
            check("Unit roster lifecycle: filtering a destroyed cached resident does not corrupt later group segment offsets",recovered,detail);
        }
    }
}
