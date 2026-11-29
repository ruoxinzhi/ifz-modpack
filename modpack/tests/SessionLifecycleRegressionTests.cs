using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;

internal static class SessionLifecycleRegressionTests
{
    private enum Reason { Enemy }
    private sealed class Member
    {
        public string Id { get; set; }
        public MirrorSquad Group;
        public bool Dead;
        public void AssignGroup(MirrorSquad group, bool silent, int indexToAssign = -1)
        {
            if (Group != null) Group.Characters.Remove(this);
            Group = group;
            if (group != null && !group.Characters.Contains(this)) group.Characters.Add(this);
        }
    }
    private sealed class MirrorSquad
    {
        public List<Member> Characters { get; } = new List<Member>();
        public void MoveTo(UnityEngine.Vector3 position) { }
        public void KillAllCharacters(Reason reason)
        { foreach (var person in Characters) person.Dead = true; Characters.Clear(); }
    }
    private sealed class ResourceEvents
    {
        public event Action OnResourcesUpdated;
        public void Change() { if (OnResourcesUpdated != null) OnResourcesUpdated(); }
    }

    public static void Run(Action<string, bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-lifecycle-" + Guid.NewGuid().ToString("N"));
        string previous = NetCoop.CurrentOwner;
        var population = NetPopulation.Export();
        try
        {
            NetCoop.Enter("p0"); NetCoop.RegisterSquad(9101);
            NetCoop.Enter("p1"); NetCoop.RegisterSquad(9102);
            NetCoop.Save(directory);
            NetCoop.Enter("p0"); bool hostClean = !NetCoop.Dirty;
            NetCoop.Enter("p1"); bool guestClean = !NetCoop.Dirty;
            check("会话持久化：成功保存后清除全部玩家的脏状态", hostClean && guestClean,
                "保存写出所有席位，不能只清当前玩家标志");
            NetCoop.Enter("p0"); NetCoop.RegisterSquad(9103);
            NetCoop.Enter("p1");
            check("会话持久化：当前上下文不同仍能发现其他玩家的改动", NetCoop.Dirty,
                "自动保存必须观察全房间而非默认p1");
            NetCoop.Save(directory);
            var person = new PopulationRegressionTests.Resident { Id = "dirty-person" };
            NetPopulation.Bind(person, "p1");
            check("会话持久化：新增人物归属触发保存", NetCoop.Dirty,
                "不能等别的任务碰巧改了账本才保存人口归属");
            NetCoop.Save(directory);
            NetPopulation.Bind(person, "p1");
            check("会话持久化：重复绑定同一人物不产生虚假改动", !NetCoop.Dirty,
                "心跳和重复包不能令每次自动保存都重写文件");
            var container = new ResourceEvents();
            MethodInfo watch = typeof(NetTreasury).GetMethod("WatchContainer", BindingFlags.NonPublic | BindingFlags.Static);
            if (watch != null) watch.Invoke(null, new object[] { container, true });
            container.Change();
            check("会话持久化：原生生产和消耗的余额变化触发保存", NetCoop.Dirty,
                "原生经济不经过NetCoop.Gain，必须观察实际容器变化");
            NetCoop.Save(directory);
            if (watch != null) watch.Invoke(null, new object[] { container, false });
            container.Change();
            check("会话持久化：释放容器后停止跟踪旧资源变化", !NetCoop.Dirty,
                "旧场景容器不能污染新会话的保存状态");
        }
        finally
        {
            NetPopulation.Import(population); NetCoop.Enter(previous);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        GroupMembership(check);
        HostExit(check);
    }

    private static void HostExit(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-host-exit-" + Guid.NewGuid().ToString("N"));
        string oldPath = UnityEngine.Application.dataPath;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", flags);
        object previous = hosting.GetValue(null); var bases = NetBases.Export();
        try
        {
            UnityEngine.Application.dataPath = Path.Combine(root, "GameData");
            NetBases.Reset(); NetBases.Register("retained-home", "p1", 0, 0, null);
            hosting.SetValue(null, true);
            typeof(NetPatches).GetMethod("Leave", flags).Invoke(null, new object[] { "left by player", true });
            string path = Path.Combine(root, "IFZ.ModPack", "coop.json");
            var saved = File.Exists(path) ? Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path)) : null;
            check("会话持久化：房主离房前保存完整基地表",
                saved != null && saved["Bases"] is Newtonsoft.Json.Linq.JArray
                    && ((Newtonsoft.Json.Linq.JArray)saved["Bases"]).Count == 1,
                "不能只在模组卸载且已清空基地后才保存");
        }
        finally
        {
            hosting.SetValue(null, previous); UnityEngine.Application.dataPath = oldPath; NetBases.Import(bases);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void GroupMembership(Action<string, bool, string> check)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var saved = new Dictionary<FieldInfo, object>();
        Action<Type, string, object> set = (type, name, value) =>
        { var f = type.GetField(name, flags); saved[f] = f.GetValue(null); f.SetValue(null, value); };
        var index = (Dictionary<string, object>)typeof(NetUnits).GetField("Index", flags).GetValue(null);
        var previous = new Dictionary<string, object>(index);
        try
        {
            NetGroups.Reset(); index.Clear();
            set(typeof(NetUnits), "_bound", true);
            set(typeof(NetGroups), "_bound", true);
            set(typeof(NetGroups), "_characters", typeof(MirrorSquad).GetProperty("Characters"));
            set(typeof(NetGroups), "_moveTo", typeof(MirrorSquad).GetMethod("MoveTo"));
            set(typeof(NetGroups), "_killAll", typeof(MirrorSquad).GetMethod("KillAllCharacters"));
            var one = new Member { Id = "one" }; var old = new Member { Id = "old" };
            var added = new Member { Id = "added" }; var group = new MirrorSquad();
            one.AssignGroup(group, false); old.AssignGroup(group, false);
            index[one.Id] = one; index[old.Id] = old; index[added.Id] = added;
            NetGroups.Register("mirror-members", group);
            var state = new GroupState { Id = "mirror-members", Owner = "p1", Members = 2,
                CharacterIds = new[] { "one", "added" } };
            NetGroups.Apply(new List<GroupState> { state });
            check("小队镜像：人数相同但成员变化仍按身份补员",
                group.Characters.Count == 2 && group.Characters.Contains(one) && group.Characters.Contains(added)
                    && !group.Characters.Contains(old) && !old.Dead,
                "只比较人数会遗漏补员、换队和返回平民的人");
            state.Members = 0; state.CharacterIds = new string[0];
            NetGroups.Apply(new List<GroupState> { state });
            check("小队镜像：解散只解除编组而不杀死存活居民",
                group.Characters.Count == 0 && !one.Dead && !old.Dead && !added.Dead,
                "真实阵亡由战斗状态通道同步，人数为零不等于全部阵亡");
        }
        finally
        {
            NetGroups.Reset(); index.Clear(); foreach (var p in previous) index[p.Key] = p.Value;
            foreach (var p in saved) p.Key.SetValue(null, p.Value);
        }
    }
}
