using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using IFZ.ModPack;

internal static class GameplayPersistenceRegressionTests
{
    private sealed class Person
    {
        public string Id { get; set; }
        public string Fraction { get { return "Player"; } }
        public Gameplay.Units.Health Health { get; } = new Gameplay.Units.Health();
        public object IGroup { get; set; }
    }

    private sealed class DecoySquad : Gameplay.Units.Interfaces.IGroup
    {
        public string Id { get; set; }
        public Gameplay.Units.Group PositionSource { get; set; }
        public List<object> Characters { get; } = new List<object>();
        public UnityEngine.Vector3 Position
        {
            get { return PositionSource == null ? UnityEngine.Vector3.zero : PositionSource.Position; }
        }
    }

    private static Type Persistence
    {
        get { return typeof(InfectionControl).Assembly.GetType("IFZ.ModPack.GameplayPersistence"); }
    }

    private static object Call(string name, params object[] args)
    {
        if (name == "NativeSavedPostfix" && args.Length == 2 && object.Equals(args[0], true))
        {
            string native = (string)args[1];
            var flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo tempField = typeof(Ifz.SaveHandler).GetField("SavesTempPath", flags);
            PropertyInfo tempProperty = typeof(Ifz.SaveHandler).GetProperty("SavesTempPath", flags);
            string temporaryRoot = tempField != null ? (string)tempField.GetValue(null)
                : tempProperty != null ? (string)tempProperty.GetValue(null, null)
                : Path.Combine(UnityEngine.Application.persistentDataPath, "TempSaves");
            string temporary = Path.Combine(temporaryRoot, Path.GetFileName(native));
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
            Directory.CreateDirectory(temporary);
            File.WriteAllText(Path.Combine(temporary, "info.json"), "{\"Name\":\"persistence fixture\"}");
            File.WriteAllText(Path.Combine(temporary, "data.json"), "{}");
            Persistence.GetMethod("NativeSnapshotPreparedPostfix")?.Invoke(null, new object[] { temporary });
            if (Directory.Exists(native))
            {
                MethodInfo delete = Persistence.GetMethod("NativeSnapshotDeletePrefix");
                if (delete == null || (bool)delete.Invoke(null, new object[] { native })) Directory.Delete(native, true);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(native));
            MethodInfo move = Persistence.GetMethod("NativeSnapshotMovePrefix");
            if (move == null || (bool)move.Invoke(null, new object[] { temporary, native })) Directory.Move(temporary, native);
        }
        Type type = Persistence;
        MethodInfo method = type == null ? null : type.GetMethod(name,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return method == null ? null : method.Invoke(null, args);
    }

    private static bool Load(string directory, Person person, float now, int day, ModPackConfig config)
    {
        object result = Call("Load", directory, new object[] { person }, now, day, config);
        return result is bool && (bool)result;
    }

    private static bool Load(string directory, object[] people, float now, int day, ModPackConfig config)
    {
        object result = Call("Load", directory, people, now, day, config);
        return result is bool && (bool)result;
    }

    private static string LoadError()
    {
        PropertyInfo property = Persistence == null ? null : Persistence.GetProperty("LastLoadError");
        return property == null ? "" : property.GetValue(null, null) as string ?? "";
    }

    private static ModPackConfig Config()
    {
        return new ModPackConfig
        {
            Enabled = true, Multiplayer = new MultiplayerSection { Enabled = false },
            Infection = new InfectionSection(), Veterancy = new VeterancySection(),
            Specialization = new SpecializationSection(),
            Faction = new FactionSection { RecoveryPerDay = 0f, DaysBetweenDemands = 2 }
        };
    }

    private static void Clear()
    {
        InfectionPatches.ResetSession(); VeterancyPatches.ResetSession();
        SpecControl.Reset(); FactionControl.Reset();
        DecisionPanel.RemoveByIdPrefix("faction_");
    }

    private static void Seed(Person person, ModPackConfig config, float severity)
    {
        Clear();
        InfectionControl.Infect(person.Health, person, severity, 100f, 40f, 60f, config.Infection);
        for (int i = 0; i < 3; i++) VeterancyControl.AddKill(person.Health, person, config.Veterancy);
        VeterancyControl.AddStress(person.Health, person, 20f, 100f, 100f, config.Veterancy);
        VeterancyControl.Get(person.Health).ShellShockUntil = 125f;
        for (int i = 0; i < 6; i++) SpecControl.RecordKill(person.Health, person, false, config.Specialization);
        FactionControl.Seed(config.Faction);
        FactionControl.OnDay(5, config.Faction);
        FactionControl.ResolveRefuse(Faction.Soldiers, config.Faction);
    }

    public static void Run(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-gameplay-persistence-" + Guid.NewGuid().ToString("N"));
        string previousRoot = UnityEngine.Application.persistentDataPath;
        float previousNow = Controllers.Time.TimeController.GameplayTime;
        bool previousMarked = Ifz.SaveHandler.MarkedToLoadSave;
        var config = Config();
        try
        {
            UnityEngine.Application.persistentDataPath = root;
            Controllers.Time.TimeController.GameplayTime = 100f;
            object installed = Call("Apply", config);
            check("玩法存档：原生存读档、维修名册恢复与客机权限钩子完整安装",
                installed is int && (int)installed >= 13
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay.persistence") >= 13
                    && GameplayPersistence.NativeWorkRestoreBound,
                "原生 OnSavedSignal、WorkSerializer 和自动分工边界都必须绑定");
            string nativeA = Path.Combine(root, "Saves", "save-A");
            string sidecarA = Path.Combine(root, "IFZ.ModPack", "Saves", "save-A");
            string pathA = Path.Combine(sidecarA, "gameplay.json");
            var original = new Person { Id = "person-001" };
            Seed(original, config, 0.27f);
            Call("NativeSavePrefix");
            Call("NativeSavedPostfix", true, nativeA);
            var restored = new Person { Id = "person-001" };
            Clear();
            bool loaded = Load(sidecarA, restored, 500f, 5, config);
            InfectionCase infection = InfectionControl.Get(restored.Health);
            VeteranState veteran = VeterancyControl.Get(restored.Health);
            SpecState spec = SpecControl.Get(restored.Health);
            check("玩法存档：联机关闭时按原生人物ID恢复感染、老兵、专精和派系",
                loaded && infection != null && Math.Abs(infection.Severity - 0.27f) < 0.001f
                    && veteran != null && veteran.Kills == 3 && veteran.Rank == 1
                    && Math.Abs(veteran.Stress - 9f) < 0.001f
                    && spec != null && spec.RangedKills == 6 && spec.Role == (int)SpecRole.Sharpshooter
                    && Math.Abs(FactionControl.Loyalty(Faction.Soldiers) - 0.48f) < 0.001f
                    && InfectionControl.Get(original.Health) == null,
                "读档创建了新的Health引用，人物进度仍必须属于相同的原版ID");
            check("玩法存档：感染潜伏、用药和休克按剩余游戏时间恢复",
                loaded && infection != null && Math.Abs(infection.SymptomaticAt - 540f) < 0.001f
                    && Math.Abs(infection.NextDrugCheck - 620f) < 0.001f
                    && veteran != null && Math.Abs(veteran.ShellShockUntil - 525f) < 0.001f,
                "新时钟为500秒，保存时分别剩40、120和25秒");

            string goodSave = File.Exists(pathA) ? File.ReadAllText(pathA) : null;
            Controllers.Time.TimeController.GameplayTime = 100f;
            Seed(original, config, 0.81f);
            Call("NativeSavePrefix");
            Call("NativeSavedPostfix", false, nativeA);
            check("玩法存档：原生保存失败不覆盖上一份有效侧车",
                goodSave != null && File.ReadAllText(pathA) == goodSave,
                "失败的游戏存档不能提交另一时刻的模组进度");

            Seed(original, config, 0.27f);
            Call("NativeSavePrefix");
            Seed(new Person { Id = "new-world-person" }, config, 0.81f);
            Call("NativeSavedPostfix", true, nativeA);
            loaded = Load(sidecarA, restored, 500f, 5, config);
            infection = InfectionControl.Get(restored.Health);
            check("玩法存档：异步保存提交冻结快照而非新局静态状态",
                loaded && infection != null && Math.Abs(infection.Severity - 0.27f) < 0.001f
                    && InfectionControl.Count == 1,
                "保存开始后切换世界，也不能把新局人物和感染写入旧档");

            Seed(original, config, 0.27f);
            bool missing = Load(Path.Combine(root, "missing"), restored, 500f, 5, config);
            check("玩法存档：无侧车的新档清除上一局玩法状态",
                !missing && InfectionControl.Count == 0 && VeterancyControl.Tracked == 0
                    && SpecControl.Tracked == 0 && !FactionControl.HasDemand
                    && Math.Abs(FactionControl.Loyalty(Faction.Soldiers) - 0.6f) < 0.001f,
                "切档不能继承旧角色记录或派系忠诚");

            string broken = Path.Combine(root, "broken");
            Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "gameplay.json"), "{broken");
            Seed(original, config, 0.27f);
            bool corrupted = Load(broken, restored, 500f, 5, config);
            check("玩法存档：损坏侧车清空旧状态并明确报告读取失败",
                !corrupted && InfectionControl.Count == 0 && VeterancyControl.Tracked == 0
                    && SpecControl.Tracked == 0 && LoadError().Length > 0,
                "不能半应用数据、继承旧局或把损坏当读取成功");
            File.WriteAllText(Path.Combine(broken, "gameplay.json"), "{\"Schema\":99}");
            Seed(original, config, 0.27f);
            bool unknown = Load(broken, restored, 500f, 5, config);
            check("玩法存档：未知格式版本拒绝恢复并明确告警",
                !unknown && InfectionControl.Count == 0 && VeterancyControl.Tracked == 0
                    && SpecControl.Tracked == 0 && LoadError().Length > 0,
                "不能把未来版本字段按当前格式默默解释");

            Clear(); FactionControl.Seed(config.Faction);
            FactionControl.OnDay(1, config.Faction); FactionControl.OnDay(3, config.Faction);
            Call("NativeSavePrefix"); Call("NativeSavedPostfix", true, nativeA);
            Clear();
            loaded = Load(sidecarA, restored, 500f, 9, config);
            check("玩法存档：恢复时已过期的派系诉求按拒绝结算一次",
                loaded && !FactionControl.HasDemand && FactionControl.Refused == 1
                    && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.48f) < 0.001f,
                "过期卡不能锁住派系，也不能重新获得完整处理期限");
            Clear();
            loaded = Load(sidecarA, restored, 500f, 6, config);
            DecisionPanel.Tick();
            check("玩法存档：诉求到期当天仍保持原版决策的可处理边界",
                loaded && FactionControl.HasDemand && FactionControl.Refused == 0
                    && DecisionPanel.Current != null && DecisionPanel.Current.ExpiresOnDay == 6,
                "DecisionPanel只在day大于到期日时拒绝，恢复不得提前结算或延长期限");

            string nativeB = Path.Combine(root, "Saves", "save-B");
            string sidecarB = Path.Combine(root, "IFZ.ModPack", "Saves", "save-B");
            Seed(original, config, 0.27f);
            Call("NativeSavePrefix");
            var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task firstSave = Task.Run(async delegate
            {
                await releaseFirst.Task;
                Call("NativeSavedPostfix", true, nativeA);
            });
            Call("NativeSaveScopedPostfix", new object[] { null });
            Seed(new Person { Id = "world-B-person" }, config, 0.81f);
            Call("NativeSavePrefix");
            Task secondSave = Task.Run(delegate { Call("NativeSavedPostfix", true, nativeB); });
            Call("NativeSaveScopedPostfix", new object[] { null });
            secondSave.GetAwaiter().GetResult();
            releaseFirst.SetResult(true); firstSave.GetAwaiter().GetResult();
            loaded = Load(sidecarA, restored, 500f, 5, config);
            infection = InfectionControl.Get(restored.Health);
            var restoredB = new Person { Id = "world-B-person" };
            bool loadedB = Load(sidecarB, restoredB, 500f, 5, config);
            InfectionCase infectionB = InfectionControl.Get(restoredB.Health);
            check("玩法存档：异步保存反序完成仍提交对应世界快照",
                loaded && infection != null && Math.Abs(infection.Severity - 0.27f) < 0.001f
                    && loadedB && infectionB != null && Math.Abs(infectionB.Severity - 0.81f) < 0.001f,
                "异常恢复与自动保存没有全局串行保证，完成顺序不能决定快照归属");

            var previousCitizens = new CapturedCitizens();
            previousCitizens.Citizens.Add(original);
            GameBridge.Track(original); GameBridge.CaptureCitizens(previousCitizens);
            Ifz.SaveHandler.MarkedToLoadSave = false;
            Call("NativeInitPostfix");
            check("玩法存档：初始化新世界时清除旧居民控制器和后备人物引用",
                GameBridge.PlayerCitizens().Count == 0,
                "旧普通C#控制器不会由Unity销毁判空自动失效");

            Clear();
            var survivors = new List<Person>();
            for (int i = 0; i < 700; i++)
            {
                var person = new Person { Id = "many-" + i }; survivors.Add(person);
                SpecControl.RecordKill(person.Health, person, false, config.Specialization);
            }
            SpecState first = SpecControl.Get(survivors[0].Health);
            check("玩法进度：超过512名活居民不清空全殖民地专精",
                SpecControl.Tracked == 700 && first != null && first.RangedKills == 1,
                "只回收死亡和销毁的对象，不能清空仍活着的居民");

            DecoyPersistence(check, root, config);
            MinePersistence(check, root, config);
            DeploymentPersistence(check, root, config);
        }
        finally
        {
            Call("RemoveAll"); Clear();
            UnityEngine.Application.persistentDataPath = previousRoot;
            Controllers.Time.TimeController.GameplayTime = previousNow;
            Ifz.SaveHandler.MarkedToLoadSave = previousMarked;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static float _mineRadius, _mineDamage;

    private static void DeploymentPersistence(Action<string, bool, string> check,
        string root, ModPackConfig config)
    {
        Type pendingType = typeof(GameplayPresentation).GetNestedType(
            "PendingDeployment", BindingFlags.NonPublic);
        FieldInfo listField = typeof(GameplayPresentation).GetField(
            "PendingDeployments", BindingFlags.NonPublic | BindingFlags.Static);
        const BindingFlags pendingFields = BindingFlags.Instance
            | BindingFlags.Public | BindingFlags.NonPublic;
        if (pendingType == null || listField == null)
        {
            check("Deployment persistence: pending site state is available", false,
                "private pending deployment storage was not found");
            return;
        }
        IList pending = listField.GetValue(null) as IList;
        var original = new List<object>();
        foreach (object entry in pending) original.Add(entry);
        try
        {
            pending.Clear();
            var squad = new DecoySquad { Id = "squad-deployment-save" };
            var member = new Person { Id = "deployment-member-001", IGroup = squad };
            squad.Characters.Add(member);
            object queued = Activator.CreateInstance(pendingType, true);
            pendingType.GetField("Squad", pendingFields).SetValue(queued, squad);
            pendingType.GetField("Owner", pendingFields).SetValue(queued, "p0");
            pendingType.GetField("Action", pendingFields).SetValue(queued, (byte)1);
            pendingType.GetField("Position", pendingFields).SetValue(queued, new UnityEngine.Vector3(40f, 0f, 60f));
            pendingType.GetField("Elapsed", pendingFields).SetValue(queued, 24f);
            pendingType.GetField("Timeout", pendingFields).SetValue(queued, 180f);
            pending.Add(queued);

            string native = Path.Combine(root, "Saves", "deployment-save");
            string sidecar = Path.Combine(root, "IFZ.ModPack", "Saves", "deployment-save");
            Call("NativeSavePrefix");
            Call("NativeSavedPostfix", true, native);
            pending.Clear();

            var restoredSquad = new DecoySquad { Id = "squad-deployment-save" };
            var restoredMember = new Person { Id = "deployment-member-001", IGroup = restoredSquad };
            restoredSquad.Characters.Add(restoredMember);
            bool loaded = Load(sidecar, new object[] { restoredMember }, 500f, 5, config);
            List<SquadDeploymentProgress> restored = GameplayPresentation.CaptureDeployments();
            check("Deployment persistence: a squad keeps traveling to its saved placement site",
                loaded && restored.Count == 1 && restored[0].Owner == "p0"
                    && restored[0].Action == 1 && restored[0].SquadId == restoredSquad.Id
                    && restored[0].MemberIds != null && restored[0].MemberIds.Length == 1
                    && restored[0].MemberIds[0] == restoredMember.Id
                    && Math.Abs(restored[0].Elapsed - 24f) < 0.001f
                    && Math.Abs(restored[0].Timeout - 180f) < 0.001f
                    && Math.Abs(restored[0].X - 40f) < 0.001f
                    && Math.Abs(restored[0].Z - 60f) < 0.001f
                    && GameplayPresentation.DeploymentState(restoredSquad) == GameplayPresentation.DeploymentMine,
                "loaded=" + loaded + " count=" + restored.Count
                    + (restored.Count == 0 ? "" : " elapsed=" + restored[0].Elapsed
                        + " owner=" + restored[0].Owner + " squad=" + restored[0].SquadId));
        }
        finally
        {
            pending.Clear();
            foreach (object entry in original) pending.Add(entry);
        }
    }

    private static void DecoyPersistence(Action<string, bool, string> check,
        string root, ModPackConfig config)
    {
        var squad = new DecoySquad { Id = "squad-decoy-save" };
        var person = new Person { Id = "decoy-member-001", IGroup = squad };
        var secondPerson = new Person { Id = "decoy-member-002", IGroup = squad };
        squad.Characters.Add(person);
        squad.Characters.Add(secondPerson);
        squad.PositionSource = new Gameplay.Units.Group { StubPos = new UnityEngine.Vector3(12f, 0f, 18f) };
        FieldInfo factory = typeof(DecoyPatches).GetField("GroundTargetFactory",
            BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo destroyer = typeof(DecoyPatches).GetField("GroundTargetDestroyer",
            BindingFlags.NonPublic | BindingFlags.Static);
        object oldFactory = factory.GetValue(null), oldDestroyer = destroyer.GetValue(null);
        try
        {
            DecoyPatches.Apply(config);
            factory.SetValue(null, new Func<UnityEngine.Vector3, object>(delegate { return new object(); }));
            destroyer.SetValue(null, new Action<object>(delegate { }));
            int payments = 0;
            float hourSeconds = GameBridge.HourSeconds > 0f ? GameBridge.HourSeconds : 60f;
            Controllers.Time.TimeController.GameplayTime = 100f;
            string started = DecoyControl.TryStart(squad, config.Decoy, 100f, 100f,
                delegate (float amount) { payments++; return true; });
            DecoyControl.OnRedirected();
            DecoyControl.Tick(config.Decoy, 130f, true, delegate { return true; });

            string native = Path.Combine(root, "Saves", "decoy-save");
            string sidecar = Path.Combine(root, "IFZ.ModPack", "Saves", "decoy-save");
            Call("NativeSavePrefix");
            Call("NativeSavedPostfix", true, native);
            DecoyPatches.ResetSession();

            var restoredSquad = new DecoySquad { Id = "squad-decoy-save" };
            var restoredPerson = new Person { Id = "decoy-member-001", IGroup = restoredSquad };
            var otherSquad = new DecoySquad { Id = "squad-decoy-other" };
            var movedPerson = new Person { Id = "decoy-member-002", IGroup = otherSquad };
            otherSquad.Characters.Add(movedPerson);
            restoredSquad.Characters.Add(restoredPerson);
            object[] restoredPeople = { movedPerson, restoredPerson };
            bool decoyEnabled = config.Decoy.Enabled;
            config.Decoy.Enabled = false;
            bool disabledLoad = Load(sidecar, restoredPeople, 500f, 5, config)
                && !DecoyControl.Active;
            config.Decoy.Enabled = decoyEnabled;
            bool loaded = Load(sidecar, restoredPeople, 500f, 5, config);
            int paidAfterLoad = payments;
            DecoyControl.Tick(config.Decoy, 500f, true, delegate { payments++; return true; });
            bool paidUnchanged = payments == paidAfterLoad;
            float secondPaymentAt = 500f + hourSeconds - 30f;
            DecoyControl.Tick(config.Decoy, secondPaymentAt, true,
                delegate { payments++; return true; });
            DecoyControl.Tick(config.Decoy, secondPaymentAt + 1f, true,
                delegate { payments++; return true; });
            check("Decoy persistence restores the paid target without charging again",
                started == null && disabledLoad && loaded && DecoyControl.Active
                    && object.ReferenceEquals(DecoyControl.Squad, restoredSquad)
                    && DecoyControl.Redirects == 1
                    && Math.Abs(DecoyControl.HoursLeft - (5f - 1f / hourSeconds)) < 0.002f
                    && paidAfterLoad == 1 && paidUnchanged && payments == 2
                    && DecoyControl.GroundTarget != null,
                "started=" + (started ?? "ok") + " disabledLoad=" + disabledLoad + " loaded=" + loaded
                    + " squad=" + object.ReferenceEquals(DecoyControl.Squad, restoredSquad)
                    + " redirects=" + DecoyControl.Redirects
                    + " paid=" + paidAfterLoad + "/" + paidUnchanged
                    + " target=" + (DecoyControl.GroundTarget != null)
                    + " payments=" + payments + " hours=" + DecoyControl.HoursLeft);
        }
        finally
        {
            DecoyPatches.RemoveAll();
            factory.SetValue(null, oldFactory);
            destroyer.SetValue(null, oldDestroyer);
        }
    }

    private static int RecordMineDetonation(Mine mine)
    {
        _mineRadius = mine.Radius; _mineDamage = mine.Damage; return 2;
    }

    private static void MinePersistence(Action<string, bool, string> check, string root, ModPackConfig config)
    {
        string native = Path.Combine(root, "Saves", "mine-save");
        string directory = Path.Combine(root, "IFZ.ModPack", "Saves", "mine-save");
        string path = Path.Combine(directory, "gameplay.json");
        float radius = MinefieldControl.Radius, damage = MinefieldControl.Damage;
        float delay = MinefieldControl.ArmSeconds;
        bool mineEnabled = config.Minefield.Enabled;
        int charges = 0;
        try
        {
            MinefieldControl.Reset();
            MinefieldControl.Radius = 4.5f; MinefieldControl.Damage = 90f; MinefieldControl.ArmSeconds = 1.5f;
            MinefieldControl.Consume = delegate { charges++; return true; };
            MinefieldControl.EnemiesInRadius = delegate { return new List<object> { new object() }; };
            MinefieldControl.Detonate = delegate { return 3; };
            MinefieldControl.TryPlace(new UnityEngine.Vector3(1f, 2f, 3f), 10f);
            MinefieldControl.Tick(12f);
            MinefieldControl.TryPlace(new UnityEngine.Vector3(11f, 12f, 13f), 95f);
            MinefieldControl.TryPlace(new UnityEngine.Vector3(21f, 22f, 23f), 99.5f);
            Controllers.Time.TimeController.GameplayTime = 100f;
            Call("NativeSavePrefix");
            MinefieldControl.ResetSession();
            MinefieldControl.TryPlace(new UnityEngine.Vector3(999f, 0f, 999f), 100f);
            Call("NativeSavedPostfix", true, native);
            int beforeLoad = charges;
            bool loaded = Load(directory, new Person { Id = "mine-owner" }, 500f, 5, config);
            bool restored = loaded && MinefieldControl.Mines.Count == 2;
            Mine armed = restored ? MinefieldControl.Mines[0] : null;
            Mine waiting = restored ? MinefieldControl.Mines[1] : null;
            check("地雷存档：原生成功保存恢复冻结的已付地雷位置、参数和统计，不二次扣弹药",
                restored && armed.Pos.x == 11f && armed.Pos.y == 12f && armed.Pos.z == 13f
                    && waiting.Pos.x == 21f && waiting.Pos.y == 22f && waiting.Pos.z == 23f
                    && armed.Radius == 4.5f && armed.Damage == 90f
                    && MinefieldControl.Placed == 3 && MinefieldControl.Detonations == 1
                    && MinefieldControl.Kills == 3 && charges == beforeLoad,
                "保存开始后新增的地雷不能进入快照，恢复也不能再次消耗弹药");
            check("地雷存档：已武装地雷立即就绪，未结束引信按新世界时钟恢复剩余时间",
                restored && Math.Abs(armed.ArmedAt - 500f) < 0.001f
                    && Math.Abs(waiting.ArmedAt - 501f) < 0.001f,
                "旧时钟100时第二颗雷还剩1秒，读档时钟500不能直接复用旧绝对时间");
            MinefieldPatches.Apply(config);
            check("地雷生命周期：保持启用的配置重载保留已付地雷及统计",
                MinefieldControl.Mines.Count == 2 && ReferenceEquals(MinefieldControl.Mines[0], armed)
                    && MinefieldControl.Placed == 3 && MinefieldControl.Detonations == 1 && MinefieldControl.Kills == 3,
                "重新解析原生绑定不能销毁同一世界已经花弹药放下的雷");
            MinefieldControl.EnemiesInRadius = delegate { return new List<object> { new object() }; };

            _mineRadius = _mineDamage = -1f;
            FieldInfo detonate = typeof(MinefieldControl).GetField("Detonate");
            try
            {
                detonate.SetValue(null, Delegate.CreateDelegate(detonate.FieldType,
                    typeof(GameplayPersistenceRegressionTests).GetMethod("RecordMineDetonation",
                        BindingFlags.NonPublic | BindingFlags.Static)));
            }
            catch (ArgumentException) { }
            MinefieldControl.Radius = 44f; MinefieldControl.Damage = 999f;
            int blown = MinefieldControl.Tick(500f);
            check("地雷存档：恢复后的爆炸使用每颗已放地雷自己的伤害与范围",
                blown == 1 && MinefieldControl.Mines.Count == 1
                    && _mineRadius == 4.5f && _mineDamage == 90f,
                "运行参数发生变化不能改变已经付费放下的地雷，未结束引信的另一颗继续等待");

            string good = File.ReadAllText(path);
            MinefieldControl.TryPlace(UnityEngine.Vector3.zero, 500f);
            Call("NativeSavePrefix"); Call("NativeSavedPostfix", false, native);
            check("地雷存档：原生保存失败保留此前完整快照",
                File.ReadAllText(path) == good, "不能把失败保存后的地雷状态写进有效存档");

            config.Minefield.Enabled = false;
            loaded = Load(directory, new Person { Id = "mine-owner" }, 500f, 5, config);
            check("地雷存档：关闭地雷玩法时读档不恢复旧雷或旧统计",
                loaded && MinefieldControl.Mines.Count == 0 && MinefieldControl.Placed == 0
                    && MinefieldControl.Detonations == 0 && MinefieldControl.Kills == 0,
                "禁用层不能在之后重新开启时引爆此前静态状态");
            config.Minefield.Enabled = true;

            var paper = Newtonsoft.Json.Linq.JObject.Parse(good); paper.Remove("Minefield");
            File.WriteAllText(path, paper.ToString());
            MinefieldControl.TryPlace(UnityEngine.Vector3.zero, 500f);
            loaded = Load(directory, new Person { Id = "mine-owner" }, 500f, 5, config);
            check("地雷存档：旧版缺少地雷字段仍可正常读档且不继承上一局的雷",
                loaded && MinefieldControl.Mines.Count == 0 && MinefieldControl.Placed == 0,
                "可选新增字段保持旧玩法存档兼容");

            var mine = new Newtonsoft.Json.Linq.JObject
            {
                ["X"] = 1f, ["Y"] = 2f, ["Z"] = 3f, ["Radius"] = 4.5f,
                ["Damage"] = 90f, ["ArmRemaining"] = 1f
            };
            paper["Minefield"] = new Newtonsoft.Json.Linq.JObject
            {
                ["Placed"] = 1, ["Detonations"] = 0, ["Kills"] = 0,
                ["Mines"] = new Newtonsoft.Json.Linq.JArray(mine)
            };
            var invalid = new List<KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>>
            {
                new KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>("非有限位置", p => p["Minefield"]["Mines"][0]["Y"] = float.PositiveInfinity),
                new KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>("无效范围", p => p["Minefield"]["Mines"][0]["Radius"] = 0f),
                new KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>("非有限伤害", p => p["Minefield"]["Mines"][0]["Damage"] = float.NaN),
                new KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>("负剩余引信", p => p["Minefield"]["Mines"][0]["ArmRemaining"] = -1f),
                new KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>("负统计", p => p["Minefield"]["Kills"] = -1),
                new KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>>("超过地雷上限", p =>
                {
                    var entries = (Newtonsoft.Json.Linq.JArray)p["Minefield"]["Mines"];
                    while (entries.Count <= MinefieldControl.MaxMines) entries.Add(mine.DeepClone());
                })
            };
            foreach (KeyValuePair<string, Action<Newtonsoft.Json.Linq.JObject>> scenario in invalid)
            {
                var broken = (Newtonsoft.Json.Linq.JObject)paper.DeepClone(); scenario.Value(broken);
                File.WriteAllText(path, broken.ToString()); MinefieldControl.TryPlace(UnityEngine.Vector3.zero, 500f);
                bool rejected = !Load(directory, new Person { Id = "mine-owner" }, 500f, 5, config);
                check("地雷存档：拒绝" + scenario.Key + "并清除旧世界残留",
                    rejected && MinefieldControl.Mines.Count == 0 && MinefieldControl.Placed == 0
                        && LoadError().Length > 0, "非法侧车必须整体拒绝，不能半恢复或跨档继承");
            }
        }
        finally
        {
            MinefieldControl.Reset(); MinefieldControl.Radius = radius; MinefieldControl.Damage = damage;
            MinefieldControl.ArmSeconds = delay; config.Minefield.Enabled = mineEnabled;
        }
    }

    private sealed class CapturedCitizens
    {
        public readonly List<object> Citizens = new List<object>();
    }
}
