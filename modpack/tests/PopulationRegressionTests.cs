using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class PopulationRegressionTests
{
    private static Type Population { get { return typeof(NetPatches).Assembly.GetType("IFZ.ModPack.NetPopulation"); } }
    private static object Call(string name, params object[] args)
    {
        Type type = Population;
        MethodInfo method = type == null ? null : type.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        return method == null ? null : method.Invoke(null, args);
    }
    public sealed class Home
    {
        private readonly string _id;
        public Home(string id) { _id = id; }
        public string GetId() { return _id; }
        public UnityEngine.Vector3 Position { get; set; } = new UnityEngine.Vector3(10, 0, 20);
    }
    public sealed class Housing { public object HouseValue; public object House { get { return HouseValue; } set { HouseValue = value; } } }
    public sealed class Resident
    {
        public string Id { get; set; }
        public bool IsChild { get; set; }
        public bool IsSick { get; set; }
        public bool IsUnderSquadProduction { get; set; }
        public bool IsSoldier { get; set; }
        public object CharacterInfo { get; set; }
        public bool TextureApplied, ModelScaled;
        public Housing HouseData { get; } = new Housing();
        public UnityEngine.Vector3 Position { get; set; } = new UnityEngine.Vector3(10, 0, 20);
        public float GetSquadCreationPriority() { return Id == "host-person" ? 1000 : 1; }
    }
    public sealed class NativeTransform { public UnityEngine.Vector3 position { get; set; } }
    public sealed class NativeResident
    {
        public string Id { get; set; }
        public NativeTransform transform { get; } = new NativeTransform();
        public object CharacterInfo { get; } = new { CharacterId = "position-person", Age = 25 };
        public bool IsSoldier { get; set; }
    }
    public sealed class CitizenRegistry
    {
        public readonly List<Resident> People = new List<Resident>();
        public List<Resident> CitizensList { get { return People; } }
        public IEnumerable Citizens { get { return People; } }
        public void MakeBabies(int count, bool newborns)
        { for (int i = 0; i < count; i++) People.Add(new Resident { Id = "child-" + People.Count, IsChild = true }); }
    }
    public sealed class Workers
    {
        private readonly CitizenRegistry _citizens;
        public Workers(CitizenRegistry citizens) { _citizens = citizens; }
        public Resident[] CreateNewWorkers(int amount, UnityEngine.Vector3 position)
        {
            var result = new Resident[amount];
            for (int i = 0; i < amount; i++)
            { result[i] = new Resident { Id = "worker-" + _citizens.People.Count }; _citizens.People.Add(result[i]); }
            return result;
        }
    }
    public sealed class Work
    {
        private readonly Home _home;
        public Work(Home home) { _home = home; }
        public List<Resident> Workers = new List<Resident>();
        public object GetRelatedStructure() { return _home; }
    }
    public sealed class PriorityGroup { public List<Work> _works = new List<Work>(); }
    public sealed class PriorityManager
    {
        public PriorityGroup[] _prioritiesWorks = { new PriorityGroup(), new PriorityGroup() };
        public bool FindWork(Resident person)
        {
            for (int i = _prioritiesWorks.Length-1; i >= 0; i--)
                foreach (var work in _prioritiesWorks[i]._works)
                { work.Workers.Add(person); return true; }
            return false;
        }
    }

    public sealed class RecruitWork
    {
        private readonly Home _structure;
        public readonly List<Resident> Workers = new List<Resident>();
        public RecruitWork(Home structure) { _structure = structure; }
        public Home GetRelatedStructure() { return _structure; }
    }
    public sealed class RecruitPriorityGroup { public List<RecruitWork> _works = new List<RecruitWork>(); }
    public sealed class RecruitPriorityManager
    {
        public RecruitPriorityGroup[] _prioritiesWorks =
            { new RecruitPriorityGroup(), new RecruitPriorityGroup() };
        public Resident GetLeastNeededWorker()
        {
            foreach (RecruitPriorityGroup group in _prioritiesWorks)
                foreach (RecruitWork work in group._works)
                    if (work.Workers.Count > 0)
                    {
                        Resident worker = work.Workers[0];
                        worker.IsUnderSquadProduction = true;
                        work.Workers.RemoveAt(0);
                        return worker;
                    }
            return null;
        }
    }
    public sealed class RecruitController
    {
        public IReadOnlyCollection<Resident> AvailableWorkers { get; set; } = new List<Resident>();
        private readonly RecruitPriorityManager _worksPriorityManager;
        public RecruitController(RecruitPriorityManager manager) { _worksPriorityManager = manager; }
        public Resident GetWorkerForSquad() { return _worksPriorityManager.GetLeastNeededWorker(); }
    }
    public sealed class RecruitCustomize { public int WorkManagement { get; set; } = 1; }
    public sealed class RecruitCreator
    {
        private readonly RecruitController _workController;
        private readonly RecruitCustomize _gameCustomize = new RecruitCustomize();
        public RecruitCreator(RecruitController controller) { _workController = controller; }
    }
    public static void Run(Action<string, bool, string> check)
    {
        string owner = NetCoop.CurrentOwner;
        var citizens = new CitizenRegistry();
        var host = new Resident { Id = "host-person" };
        citizens.People.Add(host);
        var home = new Home("population-home");
        var workers = new Workers(citizens);
        try
        {
            Call("Reset");
            NetCoop.BindStructure(home, "p1");
            Call("Bind", host, "p0");
            object refusal = Call("Seed", "p1", home, workers, citizens, 4, 2);
            int adults = 0, children = 0;
            foreach (var person in citizens.People)
                if (string.Equals(Call("OwnerOf", person) as string, "p1", StringComparison.Ordinal))
                { if (person.IsChild) children++; else adults++; }
            check("独立居民：认领后按开局配置生成自己的成人和儿童",
                Population != null && refusal == null && adults == 4 && children == 2
                    && citizens.People.Count == 7 && ReferenceEquals(citizens.People[0], host),
                "房主原有人口必须保留，新增居民归客人");
            Call("Seed", "p1", home, workers, citizens, 4, 2);
            check("独立居民：重试和更换总部不重复赠送人口", citizens.People.Count == 7,
                "初始化完成状态属于玩家而不是每次认领请求");
            bool housed = citizens.People.Count == 7;
            foreach (var person in citizens.People)
                if (!ReferenceEquals(person, host)) housed &= ReferenceEquals(person.HouseData.House, home);
            check("独立居民：开局居民住进自己的总部", housed && host.HouseData.House == null,
                "不能使用全局MainHeadquarter把客人居民送回房主基地");
            var selected = Call("SelectRecruitWorkers", citizens.People, 4, "p1") as Array;
            bool owned = selected != null && selected.Length == 4;
            if (selected != null)
                foreach (var person in selected)
                    owned &= !ReferenceEquals(person, host) && !((Resident)person).IsChild;
            check("独立居民：招募不会取走优先级更高的房主居民或儿童", owned,
                "原生取人前必须按玩家归属筛选");
            if (Population != null)
            {
                Population.GetField("Active").SetValue(null, (Func<bool>)(() => true));
                Population.GetField("GuestMode").SetValue(null, (Func<bool>)(() => false));
            }
            var task = new Work(home);
            object[] deniedArgs = { task, host, false };
            object denied = Call("AssignmentPrefix", deniedArgs);
            object allowed = citizens.People.Count > 1
                ? Call("AssignmentPrefix", new object[] { task, citizens.People[1], false }) : null;
            check("独立居民：生产和施工不能派入其他玩家的人",
                denied is bool && !(bool)denied && allowed is bool && (bool)allowed,
                "归属约束要在原生AddWorker边界执行");
            object snapshot = Call("Export");
            Call("Reset"); Call("Import", snapshot);
            var restored = new Resident { Id = citizens.People.Count > 1 ? citizens.People[1].Id : "missing" };
            check("独立居民：持久化按稳定人物ID恢复归属",
                (Call("OwnerOf", restored) as string) == "p1", "不能依赖进程内对象地址");
            var groups = new Gameplay.Units.SquadsController();
            var squad = new OwnedSquad { Characters = new object[] { restored } };
            groups.StubSquads.Add(squad);
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Gameplay.Units.SquadsController)] = groups;
            UnityEngine.Object[] oldScenes;
            UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
            try
            {
                UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
                GameBridge.ClearResolveCache(); NetHost.AttributePlayerSquads();
                check("独立居民：新小队按成员归属登记而不是先误标成房主",
                    NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)) == "p1",
                    "原生创建回调可能先于招募完成回调运行");
                NetCoop.BindSquad(NetHost.HandleOf(squad), "p0");
                NetHost.AttributePlayerSquads();
                check("独立居民：稳定人物归属纠正复用的旧会话小队编号",
                    NetCoop.OwnerOfSquad(NetHost.HandleOf(squad)) == "p1"
                        && !NetCoop.SquadsOf("p0").Contains(NetHost.HandleOf(squad)),
                    "读档顺序变化不能把客人小队分给房主");
            }
            finally
            {
                if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
                else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
                GameBridge.ClearResolveCache();
            }
        }
        finally
        {
            Call("Reset");
            if (Population != null)
            { Population.GetField("Active").SetValue(null, null); Population.GetField("GuestMode").SetValue(null, null); }
            NetCoop.Enter(owner);
        }
        MirrorIdentity(check);
        PriorityAssignment(check);
        RecruitmentUsesOwnedWork(check);
        NativeCreation(check);
        HostOpeningPopulation(check);
    }

    private static void HostOpeningPopulation(Action<string, bool, string> check)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo hqProperty = typeof(NetHost).GetField("_hqProperty2", flags);
        object oldProperty = hqProperty.GetValue(null);
        object oldNativeHome = Controllers.HqController.MainHeadquarter;
        var oldBases = NetBases.Export();
        var oldPopulation = NetPopulation.Export();
        var oldActive = NetPopulation.Active;
        var oldGuest = NetPopulation.GuestMode;
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            NetBases.Reset();
            NetPopulation.Reset();
            NetPopulation.Active = () => true;
            NetPopulation.GuestMode = () => false;
            hqProperty.SetValue(null, null);
            UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
            var home = new Home("opening-host-home");
            Controllers.HqController.MainHeadquarter = home;
            int created = 0;
            for (int i = 0; i < 50; i++)
            {
                var person = new Resident { Id = "opening-host-" + i };
                // Native AddCitizen raises AssignHouse before GenerateNewWorker teleports into it.
                NetPopulation.HousePrefix(person);
                created++;
                if (person.HouseData.House == null) break;
            }
            check("开局人口：先开房再选原生总部仍完整生成50名成人",
                created == 50 && NetBases.Count == 0
                    && ReferenceEquals(NetPopulation.HomeOf("p0"), home),
                "created=" + created + "；联机总部表尚未登记时不能清空原生住房");
            var guest = new Resident { Id = "opening-guest" };
            NetPopulation.Bind(guest, "p1");
            NetPopulation.HousePrefix(guest);
            check("开局人口：未选总部的客人不能借用房主原生总部",
                guest.HouseData.House == null && NetPopulation.HomeOf("p1") == null,
                "房主原生住房仅在房主归属下使用");
            NetPopulation.GuestMode = () => true;
            check("开局人口：客机不能把本地原生总部充当房主总部",
                NetPopulation.HomeOf("p0") == null,
                "镜像必须等待房主的正式总部记录");
        }
        finally
        {
            hqProperty.SetValue(null, oldProperty);
            Controllers.HqController.MainHeadquarter = oldNativeHome;
            NetBases.Import(oldBases); NetPopulation.Import(oldPopulation);
            NetPopulation.Active = oldActive; NetPopulation.GuestMode = oldGuest;
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }

    public sealed class OwnedSquad : Gameplay.Units.Group { public object[] Characters { get; set; } }

    private static void PriorityAssignment(Action<string, bool, string> check)
    {
        var home = new Home("priority-owned-home"); var other = new Home("priority-other-home");
        NetCoop.BindStructure(home, "p1"); NetCoop.BindStructure(other, "p0");
        var person = new Resident { Id = "priority-person" }; NetPopulation.Bind(person, "p1");
        var manager = new PriorityManager(); var mine = new Work(home); var theirs = new Work(other);
        manager._prioritiesWorks[1]._works.Add(theirs); manager._prioritiesWorks[0]._works.Add(mine);
        var oldActive = NetPopulation.Active; var oldGuest = NetPopulation.GuestMode;
        var prefix = typeof(NetPopulation).GetMethod("PriorityPrefix");
        var finalizer = typeof(NetPopulation).GetMethod("PriorityFinalizer");
        try
        {
            NetPopulation.Active = () => true; NetPopulation.GuestMode = () => false;
            object[] args = { manager, new object[] { person }, null };
            if (prefix != null) prefix.Invoke(null, args);
            bool assigned = manager.FindWork(person);
            var error = new InvalidOperationException("priority failure");
            object propagated = finalizer == null ? null : finalizer.Invoke(null, new[] { error, args[2] });
            check("独立居民：自动优先级派工先筛选本人工作再选择",
                assigned && mine.Workers.Count == 1 && theirs.Workers.Count == 0,
                "仅在AddWorker末端拒绝会让原生优先级管理器误以为已经派工");
            check("独立居民：嵌套优先级上下文在异常后恢复完整任务表",
                ReferenceEquals(propagated, error) && manager._prioritiesWorks[1]._works.Count == 1
                    && ReferenceEquals(manager._prioritiesWorks[1]._works[0], theirs),
                "临时过滤不能永久丢失其他玩家的任务");
        }
        finally { NetPopulation.Active = oldActive; NetPopulation.GuestMode = oldGuest; }
    }

    private static void RecruitmentUsesOwnedWork(Action<string, bool, string> check)
    {
        string oldOwner = NetCoop.CurrentOwner;
        var hostHome = new Home("recruit-host-home");
        var guestHome = new Home("recruit-guest-home");
        NetCoop.BindStructure(hostHome, "p0");
        NetCoop.BindStructure(guestHome, "p1");
        var hostWorker = new Resident { Id = "recruit-host-worker" };
        var guestWorker = new Resident { Id = "recruit-guest-worker" };
        NetPopulation.Reset();
        NetPopulation.Bind(hostWorker, "p0");
        NetPopulation.Bind(guestWorker, "p1");
        var hostWork = new RecruitWork(hostHome); hostWork.Workers.Add(hostWorker);
        var guestWork = new RecruitWork(guestHome); guestWork.Workers.Add(guestWorker);
        var manager = new RecruitPriorityManager();
        manager._prioritiesWorks[0]._works.Add(hostWork);
        manager._prioritiesWorks[1]._works.Add(guestWork);
        var creator = new RecruitCreator(new RecruitController(manager));
        var select = Population.GetMethod("SelectForRecruit", BindingFlags.NonPublic | BindingFlags.Static);
        try
        {
            object[] selected = select.Invoke(null, new object[] { creator,
                GameBridge.Member(creator, "_workController"), 1, "p1" }) as object[];
            check("独立居民：工作管理模式只从该玩家的任务撤下招募工人",
                selected != null && selected.Length == 1 && ReferenceEquals(selected[0], guestWorker)
                    && hostWork.Workers.Count == 1 && ReferenceEquals(hostWork.Workers[0], hostWorker)
                    && !hostWorker.IsUnderSquadProduction && guestWork.Workers.Count == 0
                    && guestWorker.IsUnderSquadProduction,
                "房主任务即使排在优先级表前面，也不能被客人招募误抽走");
        }
        finally
        {
            NetPopulation.Reset();
            NetCoop.Enter(oldOwner);
        }
    }

    private static void MirrorIdentity(Action<string, bool, string> check)
    {
        var state = new UnitState { Id = "citizen-stable-id", Owner = "p1", X = 12, Z = 34 };
        var info = typeof(UnitState).GetField("Info");
        const string metadata = "{\"CharacterId\":\"citizen-stable-id\",\"Name\":\"citizen\",\"Age\":25}";
        if (info != null) info.SetValue(state, metadata);
        var copy = NetCmd.DecUnits(NetCmd.EncUnits(new List<UnitState> { state }).Payload)[0];
        check("居民镜像：网络保留原生人物身份和创建信息",
            info != null && (string)info.GetValue(copy) == metadata,
            "新居民不能只发送坐标而让客机永久报告找不到人物");
        var group = new GroupState { Id = "owned-squad", Members = 2 };
        var members = typeof(GroupState).GetField("CharacterIds");
        if (members != null) members.SetValue(group, new[] { "citizen-a", "citizen-b" });
        var groupCopy = NetCmd.DecGroups(NetCmd.EncGroups(new List<GroupState> { group }).Payload)[0];
        var ids = members == null ? null : members.GetValue(groupCopy) as string[];
        check("居民镜像：小队引用同一批人物身份而不是再造人数相同的副本",
            ids != null && ids.Length == 2 && ids[0] == "citizen-a" && ids[1] == "citizen-b",
            "小队快照必须保留原生CharacterId列表");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var saved = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        { var f = typeof(NetUnits).GetField(name, flags); if (!saved.ContainsKey(f)) saved[f] = f.GetValue(null); f.SetValue(null, value); };
        var spawn = typeof(NetUnits).GetField("Spawn");
        object oldSpawn = spawn == null ? null : spawn.GetValue(null);
        try
        {
            NetUnits.Unbind();
            set("_bound", true); set("_id", typeof(Resident).GetProperty("Id"));
            set("_position", typeof(Resident).GetProperty("Position")); set("_transform", null);
            if (spawn != null) spawn.SetValue(null, (Func<UnitState, object>)(s => new Resident { Id = s.Id }));
            int applied = NetUnits.Apply(new List<UnitState> { copy });
            object first = NetUnits.Find(copy.Id);
            copy.X = 56; copy.Z = 78;
            NetUnits.Apply(new List<UnitState> { copy });
            var resident = NetUnits.Find(copy.Id) as Resident;
            check("居民镜像：缺失人物创建一次后按稳定ID复用并更新位置",
                applied == 1 && resident != null && ReferenceEquals(first, resident)
                    && resident.Position.x == 56 && resident.Position.z == 78 && NetUnits.Indexed == 1,
                "不能每帧生成新身体，也不能只增加missing计数");
            var groupBound = typeof(NetGroups).GetField("_bound", flags);
            object oldBound = groupBound.GetValue(null);
            try
            {
                groupBound.SetValue(null, true);
                using (var session = new NetSession(NetRole.Client, "unit-channel"))
                {
                    typeof(NetPatches).GetMethod("Wire", flags).Invoke(null, new object[] { session });
                    session.OnUnits(NetCmd.EncUnits(new List<UnitState> {
                        new UnitState { Id = "second-person", Owner = "p1", Info = "{}", X = 90, Z = 91 } }));
                    check("居民镜像：小队同步启用时仍接收新人物创建资料",
                        NetUnits.Find("second-person") != null,
                        "小队身份引用依赖人物包，不能把整个通道关闭");
                }
            }
            finally { groupBound.SetValue(null, oldBound); }
            set("_id", typeof(NativeResident).GetProperty("Id"));
            set("_transform", typeof(NativeResident).GetProperty("transform"));
            set("_position", typeof(NativeTransform).GetProperty("position"));
            var native = new NativeResident { Id = "position-person" };
            native.transform.position = new UnityEngine.Vector3(31, 5, 47);
            var described = typeof(NetUnits).GetMethod("Describe", flags).Invoke(null, new object[] { native, true }) as UnitState;
            check("居民镜像：发送端从人物的Transform读取位置",
                described != null && described.Id == "position-person" && described.X == 31 && described.Z == 47,
                "Transform.position不能以Character为反射调用目标");
            RoleChanges(check, set);
        }
        finally
        {
            NetUnits.Unbind(); foreach (var item in saved) item.Key.SetValue(null, item.Value);
            if (spawn != null) spawn.SetValue(null, oldSpawn);
        }
    }

    private static void RoleChanges(Action<string, bool, string> check, Action<string, object> set)
    {
        var scene = new Zenject.SceneContext();
        var converter = new Gameplay.Units.Characters.CharactersConverter();
        scene.Container.Values[typeof(Gameplay.Units.Characters.CharactersConverter)] = converter;
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache(); NetUnits.Unbind();
            set("_bound", true); set("_id", typeof(Resident).GetProperty("Id"));
            set("_position", typeof(Resident).GetProperty("Position")); set("_transform", null);
            var state = new UnitState { Id = "changing-role", Owner = "p1", Info = "{}", Soldier = true };
            NetUnits.Apply(new List<UnitState> { state });
            NetUnits.Apply(new List<UnitState> { state });
            var person = NetUnits.Find(state.Id) as Resident;
            check("居民镜像：招募后原有人物转为士兵且不重复移出工人表",
                person != null && person.IsSoldier && converter.Soldiers == 1,
                "人物坐标同步之外必须同步角色生命周期");
            state.Soldier = false;
            NetUnits.Apply(new List<UnitState> { state });
            NetUnits.Apply(new List<UnitState> { state });
            check("居民镜像：解散后原人物转回工人且只注册一次",
                person != null && !person.IsSoldier && converter.Workers == 1,
                "不能杀死解散成员或每包重复AddWorker");
            ReorderedResidents(check, converter, scene);
            converter.Soldiers = converter.Workers = 0; converter.DelayGroup = true;
            state.Id = "role-before-group"; state.Soldier = true;
            NetUnits.Apply(new List<UnitState> { state });
            state.Soldier = false; NetUnits.Apply(new List<UnitState> { state });
            check("居民镜像：编组包到达前解散也能恢复工人注册",
                converter.Soldiers == 1 && converter.Workers == 1,
                "原生IsSoldier依赖已入组，不能把未入组误当成已经恢复工人");
        }
        finally
        {
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }

    private static void ReorderedResidents(Action<string, bool, string> check,
        Gameplay.Units.Characters.CharactersConverter converter, Zenject.SceneContext scene)
    {
        using (var session = new NetSession(NetRole.Client, "resident-order"))
        {
            typeof(NetPatches).GetMethod("Wire", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { session });
            void Deliver(string id, int x, bool soldier, uint seq, uint watermark, string info = "")
            {
                var message = NetCmd.EncUnits(new List<UnitState> {
                    new UnitState { Id = id, Owner = "p1", Soldier = soldier, X = x, Info = info } });
                message.FastSequence = seq;
                message.FastWatermark = watermark;
                session.OnUnits(message);
            }

            converter.Soldiers = converter.Workers = 0;
            Deliver("changing-role", 80, true, 32, 0);
            Deliver("changing-role", 40, false, 0, 31, "{}");
            var person = NetUnits.Find("changing-role") as Resident;
            check("居民乱序：晚到的旧工人快照不能让新士兵退组",
                person != null && person.IsSoldier && converter.Soldiers == 1 && converter.Workers == 0,
                "soldiers=" + converter.Soldiers + " workers=" + converter.Workers);
            Deliver("changing-role", 90, false, 0, 32);
            Deliver("changing-role", 80, true, 32, 0);
            check("居民乱序：同水位的可靠解散仍生效，重复快包不能重新入伍",
                person != null && !person.IsSoldier && person.Position.x == 90 && converter.Workers == 1,
                "workers=" + converter.Workers);

            scene.Container.Values.Remove(converter.GetType());
            GameBridge.ClearResolveCache();
            NetUnits.BeginMovementBatch();
            try
            {
                Deliver("changing-role", 93, false, 33, 0);
                Deliver("changing-role", 100, true, 34, 0);
                Deliver("changing-role", 33, false, 0, 33);
            }
            finally { NetUnits.EndMovementBatch(true); }
            bool keptPosition = person != null && person.Position.x == 90;
            scene.Container.Values[converter.GetType()] = converter;
            GameBridge.ClearResolveCache();
            NetUnits.ApplyPending(); NetUnits.ApplyPending();
            check("居民乱序：转职服务恢复后重试最新状态一次，期间旧包不能改写位置",
                keptPosition && person.IsSoldier && converter.Soldiers == 2 && converter.Workers == 1,
                "x=" + person?.Position.x + " soldiers=" + converter.Soldiers);
            NetUnits.BeginMovementBatch();
            try
            {
                Deliver("changing-role", 140, false, 35, 0);
                Deliver("changing-role", 150, false, 36, 0);
                Deliver("changing-role", 160, true, 37, 0);
            }
            finally { NetUnits.EndMovementBatch(true); }
            check("居民积压：转职照常逐条生效，旧工人坐标不会覆盖新士兵",
                person != null && person.IsSoldier && converter.Soldiers == 3 && converter.Workers == 2
                    && person.Position.x == (NetGroups.Bound ? 140 : 160),
                "x=" + person?.Position.x + " soldiers=" + converter.Soldiers + " workers=" + converter.Workers);

            var original = NetUnits.Spawn;
            try
            {
                bool ready = false;
                NetUnits.Spawn = row => ready && row.Info == "{}" ? new Resident { Id = row.Id } : null;
                Deliver("late-home", 10, false, 0, 40, "{}");
                Deliver("late-home", 60, false, 43, 0);
                Deliver("late-home", 50, false, 42, 0);
                ready = true;
                NetUnits.ApplyPending();
                var late = NetUnits.Find("late-home") as Resident;
                check("居民乱序：等住处就绪期间只保留最新位置和创建资料",
                    late != null && late.Position.x == 60, "x=" + late?.Position.x);
                Deliver("late-home", 45, false, 41, 0);
                check("居民乱序：补建成功后仍拒绝排队期间的旧快包",
                    late != null && late.Position.x == 60, "x=" + late?.Position.x);

                Deliver("late-info", 70, true, 51, 0);
                Deliver("late-info", 20, false, 0, 50, "{}");
                var first = NetUnits.Find("late-info") as Resident;
                check("居民乱序：快包先到时旧定义只补齐身份，不能覆盖新职业",
                    first != null && first.IsSoldier, "soldier=" + first?.IsSoldier);

                NetUnits.Spawn = row => row.Owner == "p1" && row.Info == "{}" ? new Resident { Id = row.Id } : null;
                NetUnits.Apply(new List<UnitState> {
                    new UnitState { Id = "late-owner", FastSequence = 55, X = 85 },
                    new UnitState { Id = "late-owner", FastWatermark = 54, Owner = "p1", Info = "{}", X = 20 }
                });
                var owned = NetUnits.Find("late-owner") as Resident;
                check("居民乱序：名册晚到后用可靠定义补齐缺失的归属，保留新位置",
                    owned != null && owned.Position.x == 85, "x=" + owned?.Position.x);
            }
            finally { NetUnits.Spawn = original; }
        }
    }

    private static void NativeCreation(Action<string, bool, string> check)
    {
        var bases = NetBases.Export();
        var oldGuest = NetPopulation.GuestMode;
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            var scene = new Zenject.SceneContext();
            var citizens = new Controllers.CharacterLogic.CitizensController();
            var workers = new Gameplay.Units.Player.Workers.WorkersController();
            scene.Container.Values[typeof(Controllers.CharacterLogic.CitizensController)] = citizens;
            scene.Container.Values[typeof(Gameplay.Units.Player.Workers.WorkersController)] = workers;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache();
            NetBases.Register("mirror-native-home", "p1", 0, 0, new Home("mirror-native-home"));
            var adult = NetPopulation.SpawnMirror(new UnitState { Id = "native-adult", Owner = "p1",
                Info = "{\"CharacterId\":\"native-adult\",\"Age\":38,\"IsChild\":false}" }) as Resident;
            var child = NetPopulation.SpawnMirror(new UnitState { Id = "native-child", Owner = "p1",
                Info = "{\"CharacterId\":\"native-child\",\"Age\":5,\"IsChild\":true}" }) as Resident;
            check("居民镜像：成人和儿童复用完整原生创建入口",
                adult != null && adult.Id == "native-adult" && adult.TextureApplied
                    && Convert.ToInt32(GameBridge.Member(adult.CharacterInfo, "Age")) == 38
                    && child != null && child.IsChild && child.TextureApplied && child.ModelScaled,
                "只调Factory会漏掉纹理、儿童缩放及原生注册步骤");

            NetPopulation.GuestMode = () => true;
            var soldier = new UnitState { Id = "fog-soldier", Owner = "p2", Soldier = true,
                Info = "{\"CharacterId\":\"fog-soldier\",\"Age\":31,\"IsChild\":false}" };
            var visible = NetPopulation.SpawnMirror(soldier) as Resident;
            check("Fog soldier: a visible remote soldier needs no disclosed headquarters or borrowed house",
                NetPopulation.HomeOf("p2") == null && visible != null && visible.Id == "fog-soldier"
                    && NetPopulation.AttributedOwner(visible) == "p2" && visible.HouseData.House == null
                    && ReferenceEquals(visible, NetPopulation.SpawnMirror(soldier)),
                "created=" + (visible != null) + " remoteHome=" + (NetPopulation.HomeOf("p2") != null));
            var waitingChild = new UnitState { Id = "fog-child", Owner = "p2", Soldier = true,
                Info = "{\"CharacterId\":\"fog-child\",\"Age\":5,\"IsChild\":true}" };
            check("Fog soldier: a soldier flag cannot bypass the native child housing requirement",
                NetPopulation.SpawnMirror(waitingChild) == null && citizens.Citizens.Count == 1,
                "children=" + citizens.Citizens.Count);
        }
        finally
        {
            NetPopulation.GuestMode = oldGuest;
            NetBases.Import(bases);
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }
}

namespace Gameplay.Units.Characters
{
    internal sealed class CharactersConverter
    {
        public int Soldiers, Workers;
        public bool DelayGroup;
        public void ConvertToSoldier(PopulationRegressionTests.Resident person) { person.IsSoldier = !DelayGroup; Soldiers++; }
        public void ConvertToWorker(PopulationRegressionTests.Resident person) { person.IsSoldier = false; Workers++; }
    }
}

namespace Controllers.CharacterLogic
{
    internal sealed class CharacterInfo
    {
        public string CharacterId { get; set; }
        public int Age;
        public bool IsChild;
    }
    internal sealed class CitizensController
    {
        public List<PopulationRegressionTests.Resident> Citizens { get; } = new List<PopulationRegressionTests.Resident>();
        public void RemoveCitizen(Gameplay.Units.Characters.Character citizen)
        { Citizens.RemoveAll(person => person.Id == citizen.Id); }
        private void SpawnChild(CharacterInfo info)
        { Citizens.Add(new PopulationRegressionTests.Resident { Id = info.CharacterId, IsChild = true,
            CharacterInfo = info, TextureApplied = true, ModelScaled = true }); }
    }
}

namespace Gameplay.Units.Player.Workers
{
    internal sealed class WorkersController
    {
        public List<PopulationRegressionTests.Resident> Workers { get; } = new List<PopulationRegressionTests.Resident>();
        public PopulationRegressionTests.Resident CreateWorker(Controllers.CharacterLogic.CharacterInfo info)
        {
            var person = new PopulationRegressionTests.Resident { Id = info.CharacterId, TextureApplied = true,
                CharacterInfo = new Controllers.CharacterLogic.CharacterInfo { CharacterId = info.CharacterId, Age = 99 } };
            Workers.Add(person); return person;
        }
    }
}
