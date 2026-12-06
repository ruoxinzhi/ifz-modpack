using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class HordeVisibilityRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public sealed class ObjectState
    {
        public bool activeSelf { get; private set; } = true;
        public bool ParentActive = true;
        public bool activeInHierarchy { get { return activeSelf && ParentActive; } }
        public void SetActive(bool enabled) { activeSelf = enabled; }
    }

    public sealed class View
    {
        public ObjectState gameObject { get; private set; } = new ObjectState();
        public void EnableRenderer() { gameObject.SetActive(true); }
        public void DisableRenderer() { gameObject.SetActive(false); }
    }

    public sealed class Character
    {
        public ObjectState gameObject { get; private set; } = new ObjectState();
        public View View { get; private set; } = new View();
        public Group Group;
        public bool Inside;
        public int RendererEnables, ObjectEnables;
        public bool IsInsideEnterable() { return Inside; }
        public void EnableObject() { ObjectEnables++; gameObject.SetActive(true); }
        public void EnableObjectAndRenderer()
        {
            RendererEnables++;
            if (Group == null || Group.IsVisible())
            {
                View.EnableRenderer();
                gameObject.SetActive(true);
            }
        }
    }

    public sealed class Group : Gameplay.Units.Group
    {
        private bool _isVisible;
        public bool AllowShow = true;
        public int ShowCalls;
        public VehicleHandler VehicleHandler { get; set; }
        public Hideout Hideout { get; set; }
        public readonly List<Character> People = new List<Character>();
        public IReadOnlyList<Character> Characters { get { return People; } }
        public bool IsVisible() { return _isVisible; }
        public void SetVisible(bool visible) { _isVisible = visible; }
        public void Show()
        {
            ShowCalls++;
            if (_isVisible || People.Count == 0 || !AllowShow) return;
            _isVisible = true;
            if (VehicleHandler != null && VehicleHandler.HaveVehicle())
            {
                VehicleHandler.Vehicle.Show(); return;
            }
            if (Hideout != null && ReferenceEquals(Hideout.MainGroup, this)
                && Hideout.Draft.AssignMainGroupToVirtualFight) return;
            foreach (Character person in People)
                if (person.IsInsideEnterable()) person.EnableObject();
                else person.EnableObjectAndRenderer();
        }
        public Character Add(bool inside, bool rootActive, bool viewActive)
        {
            var character = new Character { Group = this, Inside = inside };
            character.gameObject.SetActive(rootActive); character.View.gameObject.SetActive(viewActive);
            People.Add(character); return character;
        }
    }

    public sealed class Vehicle
    {
        public int Shown;
        public void Show() { Shown++; }
    }
    public sealed class VehicleHandler
    {
        public Vehicle Vehicle { get; set; }
        public bool HaveVehicle() { return Vehicle != null; }
    }
    public sealed class HideoutDraft
    { public bool AssignMainGroupToVirtualFight { get; set; } }
    public sealed class Hideout
    {
        public Group MainGroup { get; set; }
        public HideoutDraft Draft { get; set; } = new HideoutDraft();
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        {
            FieldInfo field = typeof(NetHorde).GetField(name, Static);
            if (field == null) return;
            if (!saved.ContainsKey(field)) saved[field] = field.GetValue(null);
            field.SetValue(null, value);
        };
        try
        {
            NetHorde.Reset();
            set("_harmony", new HarmonyLib.Harmony("ifz.audit.visible-models"));
            set("_suppress", true);
            set("_groupCharacters", typeof(Group).GetProperty("Characters"));
            set("_groupIsVisible", typeof(Group).GetField("_isVisible", Instance));
            set("_groupShow", typeof(Group).GetMethod("Show"));
            set("_characterGameObject", typeof(Character).GetProperty("gameObject"));
            set("_gameObjectActiveSelf", typeof(ObjectState).GetProperty("activeSelf"));
            set("_gameObjectActiveInHierarchy", typeof(ObjectState).GetProperty("activeInHierarchy"));
            set("_characterView", typeof(Character).GetProperty("View"));
            set("_viewGameObject", typeof(View).GetProperty("gameObject"));
            set("_characterIsInsideEnterable", typeof(Character).GetMethod("IsInsideEnterable"));
            set("_characterEnableObjectAndRenderer", typeof(Character).GetMethod("EnableObjectAndRenderer"));
            set("_characterEnableObject", typeof(Character).GetMethod("EnableObject"));

            var hiddenView = new Group(); hiddenView.SetVisible(true);
            hiddenView.Add(false, true, false);
            Track(hiddenView);
            check("感染者显隐：角色根对象活跃但原生View关闭时不能自检通过",
                !Read(hiddenView) && !NetHorde.DiagnosticHealthy && NetHorde.VisibleGroups == 0,
                "原生Hide只会关闭首个角色View，root活跃不能当作模型证据");

            var indoor = new Group(); indoor.SetVisible(true);
            Character resident = indoor.Add(true, false, false);
            Ensure(indoor);
            check("感染者显隐：建筑内成员仅恢复逻辑对象而不强行显示模型",
                resident.gameObject.activeSelf && !resident.View.gameObject.activeSelf
                && resident.RendererEnables == 0 && resident.ObjectEnables == 1,
                "遵守原生HandleShowGroupCharacters的室内分支");

            var guarded = new Group { AllowShow = false };
            Character unrevealed = guarded.Add(false, true, false);
            bool forced = Ensure(guarded);
            check("感染者显隐：原生CanShow拒绝时不绕过迷雾或未揭示巢穴",
                !forced && !guarded.IsVisible() && !unrevealed.View.gameObject.activeSelf
                && unrevealed.RendererEnables == 0 && guarded.ShowCalls == 1,
                "不能通过强写_isVisible把原生拒绝改成成功");

            var outdoor = new Group(); outdoor.SetVisible(true);
            Character missing = outdoor.Add(false, false, false);
            bool repaired = Ensure(outdoor);
            int enabled = missing.RendererEnables;
            bool repeated = Ensure(outdoor);
            check("感染者显隐：户外缺失模型沿原生角色启用路径修复且重复快照不重复启用",
                repaired && repeated && missing.gameObject.activeInHierarchy
                && missing.View.gameObject.activeInHierarchy && enabled == 1
                && missing.RendererEnables == enabled,
                "高频尸潮快照不应反复启用已正常的模型");

            var partial = new Group(); partial.SetVisible(true);
            Character correct = partial.Add(false, true, true);
            Character invisible = partial.Add(false, true, false);
            Track(partial);
            check("感染者显隐：部分成员模型缺失也不能被同组其他可见成员掩盖",
                !Read(partial) && !NetHorde.DiagnosticHealthy,
                "一组里有一个模型显示不代表整组没有隐身成员");
            Ensure(partial);
            check("感染者显隐：只修复缺失成员后可见性诊断恢复",
                NetHorde.DiagnosticHealthy && correct.RendererEnables == 0
                && invisible.RendererEnables == 1,
                "正常成员不应重复启用");

            invisible.View.gameObject.ParentActive = false;
            check("感染者显隐：模型父对象关闭时activeSelf不能冒充可见",
                !Read(partial), "必须检查模型activeInHierarchy");

            var mounted = new Group { VehicleHandler = new VehicleHandler { Vehicle = new Vehicle() } };
            Character passenger = mounted.Add(false, false, false);
            Ensure(mounted);
            check("感染者显隐：载具组沿原生Vehicle.Show显示而不把车内成员强行打开",
                mounted.IsVisible() && mounted.VehicleHandler.Vehicle.Shown == 1
                && !passenger.gameObject.activeSelf && !passenger.View.gameObject.activeSelf
                && passenger.RendererEnables == 0,
                "原生Show的载具分支不能继续落到角色修复分支");

            var virtualFight = new Group();
            virtualFight.Hideout = new Hideout { MainGroup = virtualFight,
                Draft = new HideoutDraft { AssignMainGroupToVirtualFight = true } };
            Character virtualMember = virtualFight.Add(false, false, false);
            Ensure(virtualFight);
            check("感染者显隐：巢穴主组的原生虚拟战斗不被强行实体化",
                virtualFight.IsVisible() && !virtualMember.gameObject.activeSelf
                && !virtualMember.View.gameObject.activeSelf && virtualMember.RendererEnables == 0,
                "AssignMainGroupToVirtualFight要求保留原生隐藏成员");

            set("_groupIsVisible", null); set("_groupCharacters", null);
            set("_characterGameObject", null);
            check("感染者显隐：原生模型绑定缺失时保持未验证而不判为健康",
                !Read(new object()), "没有可检查的角色或模型不能形成可见性通过证据");
        }
        finally
        {
            NetHorde.Reset();
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
        }
    }

    private static bool Read(object group)
    { return (bool)typeof(NetHorde).GetMethod("ReadGroupVisible", Static).Invoke(null, new[] { group }); }
    private static bool Ensure(object group)
    { return (bool)typeof(NetHorde).GetMethod("EnsureVisible", Static).Invoke(null, new[] { group }); }
    private static void Track(Group group)
    {
        IDictionary mirrors = (IDictionary)typeof(NetHorde).GetField("Mirrors", Static).GetValue(null);
        mirrors.Clear();
        Type mirrorType = typeof(NetHorde).GetNestedType("MirrorWave", BindingFlags.NonPublic);
        object mirror = Activator.CreateInstance(mirrorType, true);
        IDictionary physical = (IDictionary)mirrorType.GetField("Physical", Instance).GetValue(mirror);
        physical.Add("host-group", group); mirrors.Add("host-wave", mirror);
        typeof(NetHorde).GetField("_receivedWaves", Static).SetValue(null, 1);
    }
}
