using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditLaborKindsRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    public sealed class Worker : UnityEngine.Object
    {
        public int PositionReads;
        public UnityEngine.Vector3 At;
        public object IGroup { get; set; }
        public Gameplay.Units.Health Health { get; } = new Gameplay.Units.Health();
        public UnityEngine.Vector3 Position { get { PositionReads++; return At; } }
        public bool IsDead() { return Health.IsDead(); }
    }
    public sealed class Group : UnityEngine.Object
    {
        public List<Worker> Characters { get; } = new List<Worker>();
        public bool IsDestroying { get; set; }
        public void Add(Worker worker) { Characters.Add(worker); worker.IGroup = this; }
        public void Remove(Worker worker) { Characters.Remove(worker); worker.IGroup = null; }
    }
    public sealed class Work
    {
        public int Executed;
        public float Progress { get { return Executed / 100f; } }
        public bool IsDone { get { return false; } }
        public void Execute(Worker worker) { Executed++; }
    }
    public sealed class Site : UnityEngine.Object
    {
        public Work BuildWork { get; } = new Work();
        public bool IsDone { get { return false; } }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<IDictionary, Hashtable> _tables = new Dictionary<IDictionary, Hashtable>();
        private readonly Dictionary<IList, object[]> _lists = new Dictionary<IList, object[]>();
        private readonly string _owner = NetCoop.CurrentOwner;
        internal Fixture()
        {
            Newtonsoft.Json.JsonConvert.SerializeObject(new { Warmup = true });
            foreach (Type type in new[] { typeof(NetLabor), typeof(NetBuild), typeof(NetPopulation), typeof(NetNative), typeof(NetHost), typeof(NetCatalogue), typeof(ReflectionUtil) })
                foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                {
                    if (!field.IsLiteral && !field.IsInitOnly) _fields[field] = field.GetValue(null);
                    object value = field.GetValue(null);
                    IDictionary table = value as IDictionary;
                    if (table != null) _tables[table] = new Hashtable(table);
                    IList list = value as IList;
                    if (list != null) { var old = new object[list.Count]; list.CopyTo(old, 0); _lists[list] = old; }
                }
            var owners = (IDictionary)typeof(NetCoop).GetField("SquadOwner", Hidden).GetValue(null);
            _tables[owners] = new Hashtable(owners);
            NetLabor.Reset(); NetBuild.Reset(); NetCoop.Enter("p1");
            Set(typeof(NetLabor), "_bound", true);
            Set(typeof(NetLabor), "_characters", typeof(Group).GetProperty("Characters"));
            Set(typeof(NetLabor), "_position", typeof(Worker).GetProperty("Position"));
            NetLabor.Reach = 34f; NetLabor.MaxPerSite = 6;
            Set(typeof(NetBuild), "_bound", true);
            Set(typeof(NetBuild), "_stateMachine", null);
            Set(typeof(NetBuild), "_buildWork", typeof(Site).GetProperty("BuildWork"));
            Set(typeof(NetBuild), "_isDone", typeof(Work).GetProperty("IsDone"));
            Set(typeof(NetBuild), "_progress", typeof(Work).GetProperty("Progress"));
            NetBuild.BuilderSource = (x, z) => NetLabor.Near(x, z, NetLabor.Reach);
            NetPopulation.Active = () => true; NetPopulation.GuestMode = () => false;
            Set(typeof(NetPopulation), "<Bound>k__BackingField", false);
            NetLabor.BeginFrame();
        }
        internal Group Enlist(string owner, int count)
        {
            var group = new Group(); for (int i = 0; i < count; i++) group.Add(new Worker());
            NetCoop.NoteSquadOwner(NetHost.HandleOf(group), owner); NetLabor.Enlist(group); return group;
        }
        internal Site AddSite(string owner)
        {
            var structure = new Site();
            ((IList)typeof(NetBuild).GetField("Sites", Hidden).GetValue(null)).Add(new NetBuild.Site
            { Handle = 919, Structure = structure, Work = structure.BuildWork, Owner = owner, DraftId = "labor-probe" });
            return structure;
        }
        internal static void Set(Type type, string name, object value)
        { type.GetField(name, Hidden | BindingFlags.Public).SetValue(null, value); }
        public void Dispose()
        {
            NetLabor.Reset(); NetBuild.Reset();
            foreach (var entry in _tables)
            { entry.Key.Clear(); foreach (DictionaryEntry value in entry.Value) entry.Key[value.Key] = value.Value; }
            foreach (var entry in _lists) { entry.Key.Clear(); foreach (object value in entry.Value) entry.Key.Add(value); }
            foreach (var entry in _fields) entry.Key.SetValue(null, entry.Value);
            NetCoop.Enter(_owner);
        }
    }
    internal static void Run(Action<string, bool, string> check)
    {
        DestroyedCorps(check);
        SnapshotRetirement(check);
        SnapshotOwner(check);
        RosterEdits(check);
        NativeRangeAndModes(check);
        KindsRouteThroughNative(check);
        CatalogueKinds(check);
    }
    private static void DestroyedCorps(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Group stale = world.Enlist("p1", 1); UnityEngine.Object.Destroy(stale);
            Group pending = world.Enlist("p1", 1); pending.IsDestroying = true;
            Group good = world.Enlist("p1", 1);
            Site site = world.AddSite("p1"); NetBuild.Tick(0.1f);
            check("Labor fallback: destroyed and retiring native groups cannot advance a real site",
                site.BuildWork.Executed == 1, "nativeWorkCalls=" + site.BuildWork.Executed);
            check("Labor diagnostics: destroyed corps do not inflate the living builder count",
                NetLabor.Count() == 1, "livingCount=" + NetLabor.Count());
            UnityEngine.Object.Destroy(good.Characters[0]); NetLabor.BeginFrame(); NetBuild.Tick(0.1f);
            check("Labor fallback: a destroyed character wrapper cannot reach native Execute",
                site.BuildWork.Executed == 1 && NetLabor.Count() == 0, "nativeWorkCalls=" + site.BuildWork.Executed + " livingCount=" + NetLabor.Count());
        }
    }
    private static void SnapshotRetirement(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Group group = world.Enlist("p1", 1); Worker worker = group.Characters[0];
            Site site = world.AddSite("p1"); NetLabor.Near(0, 0, 34);
            worker.Health.SetHp(0); NetBuild.Tick(0.1f);
            check("Labor fallback: a zero-health member still awaiting native removal cannot execute from its snapshot",
                site.BuildWork.Executed == 0, "nativeWorkCalls=" + site.BuildWork.Executed);
            worker.Health.SetHp(0); group.Remove(worker); NetBuild.Tick(0.1f);
            check("Labor fallback: native death and roster removal after a snapshot cannot execute a stale worker",
                site.BuildWork.Executed == 0 && NetLabor.Count() == 0, "nativeWorkCalls=" + site.BuildWork.Executed);
            worker.Health.SetHp(100); group.Add(worker); NetLabor.BeginFrame(); NetLabor.Near(0, 0, 34);
            group.Remove(worker); NetBuild.Tick(0.1f);
            check("Labor fallback: a living member detached by native AssignGroup cannot work from its old snapshot",
                site.BuildWork.Executed == 0, "nativeWorkCalls=" + site.BuildWork.Executed);
        }
    }
    private static void SnapshotOwner(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Group group = world.Enlist("p1", 1); Site mine = world.AddSite("p1");
            NetLabor.Near(0, 0, 34); NetCoop.NoteSquadOwner(NetHost.HandleOf(group), "p2");
            Site theirs = world.AddSite("p2"); NetBuild.Tick(0.1f);
            check("Labor fallback: a corrected squad owner immediately works only that owner's site",
                mine.BuildWork.Executed == 0 && theirs.BuildWork.Executed == 1,
                "oldOwnerCalls=" + mine.BuildWork.Executed + " newOwnerCalls=" + theirs.BuildWork.Executed);
        }
    }
    private static void RosterEdits(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Group first = world.Enlist("p1", 1); NetLabor.Enlist(first);
            check("Labor enlistment: repeated recruit callbacks count and select each member once",
                NetLabor.Count() == 1 && NetLabor.Near(0, 0, 34).Length == 1, "livingCount=" + NetLabor.Count());
            Group second = world.Enlist("p1", 1);
            check("Labor enlistment: a new corps is available after an earlier query in the same frame",
                NetLabor.Near(0, 0, 34).Length == 2, "near=" + NetLabor.Near(0, 0, 34).Length);
            NetLabor.Discharge(first);
            object[] found = NetLabor.Near(0, 0, 34);
            check("Labor discharge: a same-frame query cannot retain a discharged corps",
                found.Length == 1 && ReferenceEquals(found[0], second.Characters[0]), "near=" + found.Length);
            NetLabor.Reset();
            check("Labor reset: scene cleanup removes all previous builders", NetLabor.Count() == 0 && NetLabor.Near(0, 0, 34).Length == 0, "");
        }
    }
    private static void NativeRangeAndModes(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Group group = world.Enlist("p1", 8);
            for (int i = 0; i < 7; i++) group.Characters[i].At = new UnityEngine.Vector3(34f, 0, 0);
            group.Characters[7].At = new UnityEngine.Vector3(34.01f, 0, 0);
            object[] found = NetLabor.Near(0, 0, NetLabor.Reach);
            check("Labor defaults: real 34 metre reach includes its edge and the six-worker cap is respected",
                found.Length == 6 && !Array.Exists(found, value => ReferenceEquals(value, group.Characters[7])), "near=" + found.Length);
            Site site = world.AddSite("p1");
            Fixture.Set(typeof(NetPopulation), "<Bound>k__BackingField", true);
            NetBuild.Tick(0.1f);
            check("Labor mode: fully bound authoritative population keeps native assignment in charge",
                NetPopulation.Authoritative && site.BuildWork.Executed == 0, "nativeWorkCalls=" + site.BuildWork.Executed);
            Fixture.Set(typeof(NetPopulation), "<Bound>k__BackingField", false);
            NetBuild.Tick(0.1f);
            check("Labor mode: incomplete population hooks still reach the existing fallback site path",
                !NetPopulation.Authoritative && site.BuildWork.Executed == 6, "nativeWorkCalls=" + site.BuildWork.Executed);
            int reads = group.Characters[0].PositionReads; NetLabor.Unbind(); NetBuild.Tick(0.1f);
            check("Labor missing binding: a site remains pending without inventing workers or progress",
                NetLabor.Count() == 0 && site.BuildWork.Executed == 6 && group.Characters[0].PositionReads == reads, "nativeWorkCalls=" + site.BuildWork.Executed);
        }
    }
    public sealed class Draft
    {
        public string Id { get; set; } = "bld-labor-kinds-probe";
        public string PlaceableObjectType { get; set; }
    }
    public sealed class Placement : UnityEngine.MonoBehaviour
    { public Draft Draft { get; set; } }
    private static void KindsRouteThroughNative(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Fixture.Set(typeof(NetNative), "_structureDraft", typeof(Placement).GetProperty("Draft"));
            Fixture.Set(typeof(NetNative), "_draftId", typeof(Draft).GetProperty("Id"));
            Fixture.Set(typeof(NetNative), "_draftKind", typeof(Draft).GetProperty("PlaceableObjectType"));
            Fixture.Set(typeof(NetNative), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Fixture.Set(typeof(NetNative), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            NetNative.ShouldRoute = () => true; NetNative.RegisterLocal = null;
            NetNative.OrderBuildRequest = null; NetNative.OrderBuildGeometry = null;
            string[] types = { "Farm", "Minefield", "FishermanStructure", "ClayPitStructure", "Tower", "Wall", "Gate",
                "SolarFarm", "WindTurbine", "ElectricPole" };
            string[] expected = { "farm", "mine", "fish", "clay", "tower", "wall", "gate", "solar", "wind", "pole" };
            for (int i = 0; i < types.Length; i++)
            {
                string kind = null; int calls = 0;
                NetNative.OrderBuild = (id, value, x, z) => { kind = value; calls++; };
                NetNative.OnPlaced(new Placement { Draft = new Draft { PlaceableObjectType = types[i] } }, true);
                check("Kinds native routing: " + types[i] + " dispatches to its real build kind",
                    calls == 1 && kind == expected[i] && NetKinds.Placeable(kind), "calls=" + calls + " kind=" + kind);
            }
            int builds = 0, adopts = 0; NetNative.OrderBuild = (id, kind, x, z) => builds++;
            NetNative.OrderAdopt = (id, x, z) => adopts++;
            foreach (string type in new[] { "AdoptBuilding", "Building", "ConvoyStructure", "Streetlight" })
                NetNative.OnPlaced(new Placement { Draft = new Draft { PlaceableObjectType = type } }, true);
            check("Kinds native routing: adoption keeps its own command and nonplaceable native types never build",
                builds == 0 && adopts == 1, "builds=" + builds + " adopts=" + adopts);
            NetNative.ShouldRoute = () => false;
            NetNative.OnPlaced(new Placement { Draft = new Draft { PlaceableObjectType = "Farm" } }, true);
            check("Kinds single-player: disabled routing leaves native placement alone", builds == 0, "builds=" + builds);
        }
    }
    public sealed class Catalogue
    {
        public static Catalogue Instance { get; set; }
        public List<Section> Sections { get; } = new List<Section>();
        public int BuildingMenuSectionCount { get { return Sections.Count; } }
        public Section GetBuildingMenuSection(int index) { return Sections[index]; }
    }
    public sealed class Section
    {
        public string SectionId { get; set; }
        public List<Draft> PlaceableObjects { get; } = new List<Draft>();
    }
    private static void CatalogueKinds(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            var section = new Section { SectionId = "FoodProduction" };
            string[] names = { "Building", "AdoptBuilding", "Tower", "Wall", "Gate", "Farm",
                "FishermanStructure", "ConvoyStructure", "ClayPitStructure", "Minefield",
                "SolarFarm", "WindTurbine", "ElectricPole" };
            foreach (string name in names) section.PlaceableObjects.Add(new Draft { Id = "kind-" + name, PlaceableObjectType = name });
            Catalogue previous = Catalogue.Instance; Catalogue.Instance = new Catalogue(); Catalogue.Instance.Sections.Add(section);
            try
            {
                ((IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null))["Data.Building.BuildingsDatas"] = typeof(Catalogue);
                Fixture.Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
                NetCatalogue.Unload(); bool loaded = NetCatalogue.Load();
                check("Kinds catalogue: the current menu yields ten build kinds and one adoption entry",
                    loaded && NetCatalogue.Count == 11 && NetCatalogue.At(0).Kind == "adopt"
                        && NetCatalogue.At(7).Kind == "mine" && NetCatalogue.At(8).Kind == "solar"
                        && NetCatalogue.At(9).Kind == "wind" && NetCatalogue.At(10).Kind == "pole",
                    "loaded=" + loaded + " entries=" + NetCatalogue.Count);
            }
            finally { Catalogue.Instance = previous; }
        }
    }
}
