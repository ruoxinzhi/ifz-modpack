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
        SceneExit(check);
    }

    private static void HostExit(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-host-exit-" + Guid.NewGuid().ToString("N"));
        string oldPath = UnityEngine.Application.dataPath;
        string oldPersistent = UnityEngine.Application.persistentDataPath;
        bool oldGameStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        string oldSave = Ifz.SaveHandler.LastMapPlayed;
        bool oldNewGame = Ifz.SaveHandler.NewGameNoSave;
        bool oldLoading = Ifz.SaveHandler.MarkedToLoadSave;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", flags);
        FieldInfo tracked = typeof(NetPatches).GetField("_coopSaveSessionTracked", flags);
        object previous = hosting.GetValue(null); var bases = NetBases.Export();
        try
        {
            UnityEngine.Application.dataPath = Path.Combine(root, "GameData");
            UnityEngine.Application.persistentDataPath = root;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            Ifz.SaveHandler.LastMapPlayed = "save-A";
            Ifz.SaveHandler.NewGameNoSave = false;
            Ifz.SaveHandler.MarkedToLoadSave = false;
            if (tracked != null) tracked.SetValue(null, false);
            NetBases.Reset(); NetBases.Register("saved-home", "p1", 0, 0, null);
            string path = Path.Combine(root, "IFZ.ModPack", "Saves", "save-A", "coop.json");
            NetCoop.Save(Path.GetDirectoryName(path));
            string completeSave = File.ReadAllText(path);
            NetBases.Register("unsaved-home", "p2", 1, 1, null);
            hosting.SetValue(null, true);
            typeof(NetPatches).GetMethod("Leave", flags).Invoke(null,
                new object[] { "left by player", true, false });
            check("会话持久化：房主离房不把未保存的未来写入旧存档",
                File.ReadAllText(path) == completeSave,
                "侧车必须与原版保存时间一致");

            NetPatches.RemoveAll();
            check("会话持久化：离房后卸载不覆盖已保存的总部",
                completeSave != null && File.ReadAllText(path) == completeSave,
                "卸载不能把清理后的总部表重新写回磁盘");
            NetPatches.RemoveAll();
            check("会话持久化：重复卸载不改写上次有效保存",
                completeSave != null && File.ReadAllText(path) == completeSave,
                "空会话没有待保存的房主世界");

            NetBases.Reset(); NetBases.Register("retained-home", "p1", 0, 0, null);
            hosting.SetValue(null, true);
            NetPatches.RemoveAll();
            check("会话持久化：房主直接卸载不覆盖上次原生保存",
                File.ReadAllText(path) == completeSave,
                "关闭联机不能自行提交原版尚未保存的进度");

            NetBases.Reset(); NetBases.Register("loaded-home", "p1", 0, 0, null);
            string directory = Path.GetDirectoryName(path);
            NetCoop.Save(directory);
            completeSave = File.ReadAllText(path);
            NetCoop.Load(directory);
            NetPatches.Apply(new ModPackConfig { Enabled = false });
            check("会话持久化：刚读档未开房时关闭联机不覆盖侧车",
                File.ReadAllText(path) == completeSave,
                "配置重载不能把刚加载的存档当作当前房主会话写回");
        }
        finally
        {
            hosting.SetValue(null, previous);
            if (tracked != null) tracked.SetValue(null, false);
            UnityEngine.Application.dataPath = oldPath;
            UnityEngine.Application.persistentDataPath = oldPersistent;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldGameStarted;
            Ifz.SaveHandler.LastMapPlayed = oldSave;
            Ifz.SaveHandler.NewGameNoSave = oldNewGame;
            Ifz.SaveHandler.MarkedToLoadSave = oldLoading;
            NetBases.Import(bases);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class LoadingLink : INetLink
    {
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return false; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { }
        public bool TryReceive(out NetMessage message) { message = null; return false; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
    }

    private static void SceneExit(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-scene-exit-" + Guid.NewGuid().ToString("N"));
        string oldPath = UnityEngine.Application.dataPath;
        string oldPersistent = UnityEngine.Application.persistentDataPath;
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        string oldSave = Ifz.SaveHandler.LastMapPlayed;
        bool oldNewGame = Ifz.SaveHandler.NewGameNoSave;
        bool oldLoading = Ifz.SaveHandler.MarkedToLoadSave;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var fields = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_hosting", "_session", "_s", "_applied",
            "_pendingSession", "_reconnectAllowed", "_coopSaveSessionTracked",
            "_coopStartedNewGame", "_coopInitialSaveId" })
        {
            FieldInfo field = typeof(NetPatches).GetField(name, flags);
            fields[field] = field.GetValue(null);
        }
        Action<string, object> set = (name, value) =>
            typeof(NetPatches).GetField(name, flags).SetValue(null, value);
        var bases = NetBases.Export();
        NetSession loadingGuest = null;
        try
        {
            UnityEngine.Application.dataPath = Path.Combine(root, "GameData");
            UnityEngine.Application.persistentDataPath = root;
            Ifz.SaveHandler.LastMapPlayed = "save-A";
            Ifz.SaveHandler.NewGameNoSave = false;
            Ifz.SaveHandler.MarkedToLoadSave = false;
            set("_applied", false); set("_s", null); set("_session", null);
            set("_pendingSession", null); set("_reconnectAllowed", false);
            set("_coopSaveSessionTracked", false); set("_hosting", true);
            NetBases.Reset(); NetBases.Register("saved-home", "p1", 0, 0, null);
            string path = Path.Combine(root, "IFZ.ModPack", "Saves", "save-A", "coop.json");
            NetCoop.Save(Path.GetDirectoryName(path));
            string completeSave = File.ReadAllText(path);
            NetBases.Register("quit-home", "p2", 1, 1, null);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            NetPatches.Tick();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            NetPatches.Tick();
            check("会话生命周期：原生退回主菜单结束旧房间",
                !NetPatches.SessionActive && !NetPatches.Hosting,
                "原版销毁游戏世界后不能继续以房主身份广播旧世界");
            check("会话生命周期：原生退出不覆盖上一次成功存档",
                File.ReadAllText(path) == completeSave,
                "未保存退出必须同时保留旧原版世界和旧联机侧车");
            Ifz.SaveHandler.LastMapPlayed = "save-B";
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            NetPatches.Tick();
            check("会话生命周期：进入另一张地图不继承旧联机房间",
                !NetPatches.SessionActive, "新游戏必须由新的建房或入房动作建立会话");

            set("_hosting", false); set("_coopSaveSessionTracked", false);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            loadingGuest = new NetSession(NetRole.Client, "lifecycle-loading") { Diagnostic = true };
            loadingGuest.JoinOn(new LoadingLink(), 0);
            loadingGuest.Tick(0.01f);
            set("_session", loadingGuest);
            NetPatches.Tick(); NetPatches.Tick();
            check("会话生命周期：主菜单连接和等待地图加载不被误当退出",
                ReferenceEquals(typeof(NetPatches).GetField("_session", flags).GetValue(null), loadingGuest)
                    && loadingGuest.Phase == NetPhase.Handshaking,
                "只有已观察到本局开始后再结束，才关闭旧房间");
        }
        finally
        {
            if (loadingGuest != null) loadingGuest.Dispose();
            foreach (var entry in fields) entry.Key.SetValue(null, entry.Value);
            UnityEngine.Application.dataPath = oldPath;
            UnityEngine.Application.persistentDataPath = oldPersistent;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
            Ifz.SaveHandler.LastMapPlayed = oldSave;
            Ifz.SaveHandler.NewGameNoSave = oldNewGame;
            Ifz.SaveHandler.MarkedToLoadSave = oldLoading;
            NetBases.Import(bases);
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
