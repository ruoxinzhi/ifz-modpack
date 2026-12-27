using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class NativeGameplayModuleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    internal sealed class Layout : Part
    {
        public bool enabled = true, childControlWidth = true, childControlHeight = true;
        public bool childForceExpandWidth = true, childForceExpandHeight;
        public float spacing;
    }
    private sealed class BlockingPopup
    {
        public bool IsLockedOrHasActivePopup() { return true; }
        public int QueueCount { get { return 0; } }
    }
    internal sealed class Element : Part
    {
        public float minHeight, preferredHeight, flexibleHeight, minWidth, preferredWidth, flexibleWidth;
    }
    private sealed class Target : UnityEngine.Object
    {
        public string GroupName { get; set; }
        public string GetId() { return GroupName; }
        public bool IsClaimedByPlayer, IsDemolishedOrRubble, IsHq;
    }
    private sealed class Header
    {
        public UiGo gameObject;
        public UiTransform transform { get { return gameObject.transform; } }
    }
    private sealed class SquadPanel
    {
        public UiGo gameObject;
        public UiTransform transform { get { return gameObject.transform; } }
        public Header header;
        public Target Squad { get; set; }
        public bool IsPanelClose { get { return !gameObject.activeInHierarchy; } }
        public int Rebuilds;
        internal void SetSquad(Target target, object vehicles) { Squad = target; }
        public void RebuildLayout() { Rebuilds++; }
        public void ClosePanel() { gameObject.SetActive(false); }
    }
    private sealed class StructurePanel
    {
        public UiGo gameObject;
        public UiTransform transform { get { return gameObject.transform; } }
        public Header header;
        public Target Structure { get; set; }
        public bool IsPanelClose { get { return !gameObject.activeInHierarchy; } }
        public void PreparePanel(Target structure, object center = null) { Structure = structure; }
        public void RebuildLayout() { }
        public void ClosePanel() { gameObject.SetActive(false); }
    }

    private static Type _module;
    private static void Call(string name, params object[] args)
    { RegisterUiBoundary(); _module.GetMethod(name, Hidden).Invoke(null, args); }
    private static void RegisterUiBoundary()
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        types["UnityEngine.GameObject"] = typeof(UiGo);
        types["UnityEngine.RectTransform"] = typeof(UiRect);
        types["UnityEngine.UI.Image"] = typeof(Image);
        types["UnityEngine.UI.Button"] = typeof(Button);
        types["TMPro.TextMeshProUGUI"] = typeof(Label);
        types["UnityEngine.UI.VerticalLayoutGroup"] = typeof(Layout);
        types["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(Layout);
        types["UnityEngine.UI.LayoutElement"] = typeof(Element);
        types["UI.InfoPanels.SquadPanelInfo"] = typeof(SquadPanel);
        types["UI.InfoPanels.NewStructurePanelInfo"] = typeof(StructurePanel);
        typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
    }
    private static void Set(string name, object value)
    {
        var field = _module.GetField(name, Hidden);
        if (field != null) field.SetValue(null, value);
        else _module.GetProperty(name, Hidden).SetValue(null, value);
    }
    private static Header CreateHeader(UiGo panel)
    {
        var go = new UiGo("Native header", new[] { typeof(UiRect) }); go.transform.parent = panel.transform;
        return new Header { gameObject = go };
    }
    private static SquadPanel CreateSquad(Target target)
    {
        var go = new UiGo("Squad panel", new[] { typeof(UiRect) });
        ((UiRect)go.transform).sizeDelta = new Vector2(360, 600); go.AddComponent(typeof(Layout));
        return new SquadPanel { gameObject = go, header = CreateHeader(go), Squad = target };
    }
    private static Button FindButton(UiGo panel, string caption)
    {
        return UiGo.All.Where(go => go.activeInHierarchy && Descendant(go, panel))
            .Select(go => go.GetComponent(typeof(Button)) as Button).Where(button => button != null)
            .FirstOrDefault(button => UiGo.All.Where(go => Descendant(go, button.gameObject))
                .Select(go => go.GetComponent(typeof(Label)) as Label).Any(label => label?.text == caption));
    }
    private static bool Descendant(UiGo child, UiGo ancestor)
    {
        for (UiTransform node = child.transform; node != null; node = node.parent)
            if (ReferenceEquals(node, ancestor.transform)) return true;
        return false;
    }

    public static void Run(Action<string, bool, string> check)
    {
        _module = typeof(DecisionPanel).Assembly.GetType("IFZ.ModPack.NativeGameplayModule");
        check("Native gameplay module: squad and colony actions have an object-owned native entry", _module != null,
            "the implementation must be present before it can be bound");
        if (_module == null) return;
        using (new NativeUiRectificationRegressionTests.Scope(typeof(ReflectionUtil), typeof(NativeSkin), typeof(DecisionPanel)))
        {
            var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            types["UnityEngine.GameObject"] = typeof(UiGo);
            types["UnityEngine.RectTransform"] = typeof(UiRect);
            types["UnityEngine.UI.Image"] = typeof(Image);
            types["UnityEngine.UI.Button"] = typeof(Button);
            types["TMPro.TextMeshProUGUI"] = typeof(Label);
            types["UnityEngine.UI.VerticalLayoutGroup"] = typeof(Layout);
            types["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(Layout);
            types["UnityEngine.UI.LayoutElement"] = typeof(Element);
            types["UI.InfoPanels.SquadPanelInfo"] = typeof(SquadPanel);
            types["UI.InfoPanels.NewStructurePanelInfo"] = typeof(StructurePanel);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            float oldTime = Time.unscaledTime;
            try { Lifecycle(check); StructureOwnership(check); }
            finally { Call("RemoveAll"); UiGo.All.Clear(); Time.unscaledTime = oldTime; }
        }
    }

    private static void StructureOwnership(Action<string, bool, string> check)
    {
        var saved = new[] { "_hosting", "_session", "_mySeat", "_guestRecovery", "_guestReadySent", "_reconnectAllowed", "_pendingSession" }
            .Select(name => typeof(NetPatches).GetField(name, Hidden)).ToDictionary(f => f, f => f.GetValue(null));
        var owners = NetCoop.ExportStructureOwners();
        var target = new Target { GroupName = "ui-ownership-house" };
        var go = new UiGo("Ownership panel", new[] { typeof(UiRect) }); go.AddComponent(typeof(Layout));
        var panel = new StructurePanel { gameObject = go, header = CreateHeader(go), Structure = target };
        Func<int> rows = () => UiGo.All.Count(item => item.activeInHierarchy && Descendant(item, go) && item.name == "IFZ.ModPack.Gameplay");
        Action refresh = () => { Time.unscaledTime += 1f; Call("Tick"); };
        using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version))
        try
        {
            foreach (FieldInfo field in saved.Keys) field.SetValue(null, field.FieldType == typeof(bool) ? (object)false : null);
            Call("Apply");
            Set("ShowStructureModule", (Func<object, bool>)UiGameplayBridge.CanControlStructure);
            Set("CanSubmit", (Func<bool>)(() => true));
            int opened = 0, repaired = 0, refreshed = 0;
            Set("RefreshStructurePanel", (Action<object, object>)((sender, building) =>
            {
                if (ReferenceEquals(sender, panel) && ReferenceEquals(building, target)) refreshed++;
            }));
            Set("OpenColony", (Action)(() => opened++)); Set("Repair", (Action)(() => repaired++));

            Call("StructurePreparedPostfix", panel, target);
            check("Native gameplay module: an unclaimed structure receives no colony controls", rows() == 0,
                "the single-player panel has no mod label, actions, or empty layout row");
            target.IsClaimedByPlayer = true;
            for (int i = 0; i < 5; i++) refresh();
            check("Native gameplay module: a native claim mounts one row without reopening", rows() == 1,
                "an open single-player panel follows the native claim");
            target.IsClaimedByPlayer = false; refresh();
            check("Native gameplay module: unclaiming the open panel removes its entire row", rows() == 0,
                "a permanent read-only caption must not displace native controls");

            target.IsClaimedByPlayer = true;
            typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
            typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, "p0");
            NetCoop.ImportStructureOwners(null);
            Call("StructurePreparedPostfix", panel, target);
            for (int i = 0; i < 5; i++) refresh();
            check("Native gameplay module: a native claim alone cannot identify the host as owner", rows() == 0,
                "the player claim flag is shared by every base");
            NetCoop.BindStructure(target, "p1"); refresh();
            check("Native gameplay module: a visitor cannot open colony controls on another player's structure", rows() == 0,
                "a host looking at a guest building gets only the native panel");
            int previous = refreshed; refresh();
            check("Native gameplay module: native recruitment checks continue on a foreign panel without a mod row",
                previous > 0 && refreshed == previous + 1, "a hidden maintenance bar must not skip the native ownership check");

            typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(guest, NetPhase.Active);
            typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, false);
            typeof(NetPatches).GetField("_session", Hidden).SetValue(null, guest);
            typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, "p1");
            refresh();
            Button manage = FindButton(go, "基地管理"), repair = FindButton(go, "维修全基地");
            manage?.onClick.Invoke(); repair?.onClick.Invoke();
            check("Native gameplay module: a late ownership assignment restores both actions for the current guest",
                rows() == 1 && opened == 1 && repaired == 1, "only the identified player can use the base controls");
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { target.GetId(), "p0" } });
            manage?.onClick.Invoke(); repair?.onClick.Invoke(); refresh();
            check("Native gameplay module: owner transfer blocks both old callbacks before refresh and releases the layout",
                rows() == 0 && opened == 1 && repaired == 1, "the same target now belongs to a different seat");
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { target.GetId(), "p1" } }); refresh();
            manage?.onClick.Invoke(); repair?.onClick.Invoke();
            check("Native gameplay module: reassignment does not revive retired callbacks",
                rows() == 1 && opened == 1 && repaired == 1 && !ReferenceEquals(manage, FindButton(go, "基地管理")),
                "a fresh row has replaced the stale controls");
            target.IsClaimedByPlayer = false; refresh();
            check("Native gameplay module: stale multiplayer ownership cannot override an unclaimed native structure",
                rows() == 0, "both the native claim and matching ownership are required");
            target.IsClaimedByPlayer = true; target.IsDemolishedOrRubble = true; refresh();
            check("Native gameplay module: rubble cannot regain base controls from stale ownership", rows() == 0,
                "a demolished building may still have an owner in an older snapshot");
            target.IsDemolishedOrRubble = false;
            typeof(NetPatches).GetField("_session", Hidden).SetValue(null, null);
            typeof(NetPatches).GetField("_guestRecovery", Hidden).SetValue(null, true); refresh();
            check("Native gameplay module: reconnecting never falls back to single-player structure authority", rows() == 0,
                "no structures become local while an old guest world is recovering");
            using (new NativeUiRectificationRegressionTests.Scope(typeof(NetBases)))
            {
                typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
                typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, "ui-hq-owner");
                typeof(NetPatches).GetField("_guestRecovery", Hidden).SetValue(null, false);
                target.IsHq = true;
                NetBases.Register(target.GetId(), "ui-hq-owner", 0, 0, target); refresh();
                Button oldManage = FindButton(go, "基地管理");
                NetBases.Register("ui-next-hq", "ui-hq-owner", 10, 0, null);
                oldManage?.onClick.Invoke(); refresh();
                check("Native gameplay module: moving headquarters retires controls on the former HQ",
                    oldManage != null && rows() == 0 && opened == 1,
                    "the historical headquarters still has an owner but is no longer the active base");
            }
        }
        finally
        {
            Call("RemoveAll");
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            NetCoop.ImportStructureOwners(owners);
        }
    }

    private static void Lifecycle(Action<string, bool, string> check)
    {
        NativeSkin.Reset();
        Call("Apply");
        var first = new Target { GroupName = "东部巡逻队" };
        var second = new Target { GroupName = "西部巡逻队" };
        var main = CreateSquad(first); var secondary = CreateSquad(second);
        bool allowed = true, ready = true;
        var submitted = new List<string>();
        int firstDeployment = GameplayPresentation.DeploymentNone;
        int secondDeployment = GameplayPresentation.DeploymentNone;
        var cancelled = new List<string>();
        Set("CanControl", (Func<object, bool>)(target => allowed));
        Set("CanSubmit", (Func<bool>)(() => ready));
        Set("SquadSummary", (Func<object, string>)(target => ((Target)target).GroupName + "：布雷需6发弹药，布防10秒"));
        Set("SquadPreview", (Func<object, string>)(target => "诱饵：未启用\n布雷：余2枚"));
        Set("DeploymentState", (Func<object, int>)(target =>
            ReferenceEquals(target, first) ? firstDeployment : secondDeployment));
        Set("CancelDeployment", (Action<object, byte>)((target, action) =>
            cancelled.Add(((Target)target).GroupName + "/" + action)));
        NativeGameplayPlacement.CanControl = target => allowed;
        NativeGameplayPlacement.CanSubmit = () => ready;
        NativeGameplayPlacement.Submit = (target, action, point) =>
            submitted.Add(((Target)target).GroupName + "/" + (action == 1 ? "mine" : "decoy")
                + "@" + point.x + "," + point.z);
        Call("SquadPreparedPostfix", main, first); Call("SquadPreparedPostfix", secondary, second);
        Button mainMine = FindButton(main.gameObject, "布雷"), secondaryDecoy = FindButton(secondary.gameObject, "诱饵");
        check("Native gameplay module: main and secondary panels bind separate squad controls",
            mainMine != null && secondaryDecoy != null && main.Rebuilds > 0 && secondary.Rebuilds > 0,
            "both native panel instances keep their own target and layout");
        check("Native gameplay module: controls stay legible before any native skin is captured",
            mainMine?.targetGraphic is Image image && image.raycastTarget && image.color is Color tint
                && tint.r < .3f && tint.g < .3f && tint.b < .3f && tint.a == 1f,
            "a button with a light caption needs an opaque dark background");
        mainMine?.onClick.Invoke(); secondaryDecoy?.onClick.Invoke();
        check("Native gameplay module: mine and decoy buttons wait for a map placement before submitting",
            submitted.Count == 0 && NativeGameplayPlacement.Active
                && ReferenceEquals(NativeGameplayPlacement.Target, second) && NativeGameplayPlacement.Action == 0,
            "a panel click must only enter placement mode for the clicked panel target; submitted=" + string.Join(",", submitted));
        MapEssentials.Map.RawBound = new Rect(-100, -100, 200, 200);
        NativeGameplayPlacement.TryPlace(new Vector3(40, 0, 50));
        mainMine?.onClick.Invoke(); NativeGameplayPlacement.TryPlace(new Vector3(12, 0, 34));
        check("Native gameplay module: a valid map click submits the chosen decoy or mine coordinate once",
            submitted.SequenceEqual(new[] { "西部巡逻队/decoy@40,50", "东部巡逻队/mine@12,34" }),
            string.Join(",", submitted));
        firstDeployment = GameplayPresentation.DeploymentNone;
        secondDeployment = GameplayPresentation.DeploymentMine;
        Time.unscaledTime += 1; Call("Tick");
        Button cancelTravel = FindButton(secondary.gameObject, "取消前往");
        Button availableMine = FindButton(main.gameObject, "布雷");
        var secondarySurface = UiGo.All.Single(go => go.activeInHierarchy && Descendant(go, secondary.gameObject)
            && go.name == "IFZ.ModPack.Gameplay");
        var secondarySummary = secondarySurface.transform.Children
            .Single(child => child.gameObject.name == "Label").gameObject;
        string travelText = ((Label)secondarySummary.GetComponent(typeof(Label))).text;
        cancelTravel?.onClick.Invoke();
        check("Native gameplay module: a travelling deployment exposes cancel without blocking another squad",
            cancelTravel != null && cancelTravel.interactable && availableMine != null && availableMine.interactable
                && travelText.Contains("正在前往布雷点") && cancelled.SequenceEqual(new[] { "西部巡逻队/1" })
                && submitted.Count == 2,
            "cancel=" + (cancelTravel == null ? "missing" : cancelTravel.interactable.ToString())
                + " other=" + (availableMine == null ? "missing" : availableMine.interactable.ToString())
                + " cancelled=" + string.Join(",", cancelled) + " text=" + travelText);
        firstDeployment = secondDeployment = GameplayPresentation.DeploymentNone;
        Time.unscaledTime += 1; Call("Tick");
        check("Native gameplay module: clearing travel restores the normal placement actions",
            FindButton(main.gameObject, "布雷")?.interactable == true
                && FindButton(secondary.gameObject, "诱饵")?.interactable == true
                && cancelled.Count == 1,
            "normal actions were not restored after travel");
        var canvas = new UiGo("Native info panels canvas", new[] { typeof(UiRect) });
        main.transform.parent = canvas.transform; secondary.transform.parent = canvas.transform;
        canvas.SetActive(false); Time.unscaledTime += 1; Call("Tick");
        mainMine?.onClick.Invoke();
        canvas.SetActive(true); Time.unscaledTime += 1; Call("Tick");
        check("Native gameplay module: restoring the native UI layer retains both instance bindings and controls",
            ReferenceEquals(FindButton(main.gameObject, "布雷"), mainMine)
                && ReferenceEquals(FindButton(secondary.gameObject, "诱饵"), secondaryDecoy) && submitted.Count == 2,
            "native OnLayersUpdated restores the canvas without SetSquad or PreparePanel");
        main.Squad = second;
        mainMine?.onClick.Invoke();
        check("Native gameplay module: stale controls cannot command a target after a native swap", submitted.Count == 2,
            "target identity is rechecked at dispatch, before any resource command");
        Call("SquadPreparedPostfix", main, second);
        Button nextMine = FindButton(main.gameObject, "布雷");
        allowed = false; nextMine?.onClick.Invoke();
        ready = false; allowed = true; nextMine?.onClick.Invoke();
        check("Native gameplay module: permission changes and baseline readiness reject stale clicks", submitted.Count == 2,
            "permission and readiness are read again even before the next display tick");
        Time.unscaledTime += 1; Call("Tick");
        var module = UiGo.All.Single(go => go.activeInHierarchy && Descendant(go, main.gameObject)
            && go.name == "IFZ.ModPack.Gameplay");
        var summary = module.transform.Children.Single(child => child.gameObject.name == "Label").gameObject;
        var pendingText = ((Label)summary.GetComponent(typeof(Label))).text;
        var lines = (Element)summary.GetComponent(typeof(Element));
        var surface = (Element)module.GetComponent(typeof(Element));
        var row = (Element)module.transform.Children.Single(child => child.gameObject.name == "Actions").gameObject.GetComponent(typeof(Element));
        check("Native gameplay module: waiting controls visibly disable while retaining object status",
            nextMine != null && !nextMine.interactable && pendingText.Contains("西部巡逻队")
                && pendingText.Contains("诱饵：未启用") && pendingText.Contains("布雷：余2枚")
                && pendingText.Contains("等待同步或当前操作结束"),
            "mineEnabled=" + (nextMine == null ? "missing" : nextMine.interactable.ToString()) + "; status=" + pendingText);
        check("Native gameplay module: waiting status and actions fit the same native panel",
            lines.minHeight >= 20f * pendingText.Split('\n').Length && lines.preferredHeight >= lines.minHeight
                && surface.minHeight >= lines.preferredHeight + row.minHeight + 14f && surface.preferredHeight >= surface.minHeight,
            "summary=" + lines.minHeight + ", panel=" + surface.minHeight);
        int rebuilds = main.Rebuilds;
        Time.unscaledTime += 1; Call("Tick");
        check("Native gameplay module: unchanged waiting status leaves layout intact", main.Rebuilds == rebuilds,
            "repeated status refreshes should not force the surrounding native panel to rebuild");
        ready = true; Time.unscaledTime += 1; Call("Tick"); nextMine?.onClick.Invoke();
        NativeGameplayPlacement.TryPlace(new Vector3(20, 0, 30));
        check("Native gameplay module: ready status gives the panel its compact height back",
            lines.preferredHeight == 40f && lines.minHeight == 40f && surface.minHeight == 84f && surface.preferredHeight == 84f,
            "summary=" + lines.minHeight + ", panel=" + surface.minHeight);
        check("Native gameplay module: a recovered baseline restores the existing native command",
            submitted.LastOrDefault() == "西部巡逻队/mine@20,30" && submitted.Count == 3,
            "ready recovery enables one current command");
        FieldInfo installedField = typeof(NativeGameplayPlacement).GetField("_installed", Hidden);
        FieldInfo primaryField = typeof(NativeGameplayPlacement).GetField("_primaryHooks", Hidden);
        FieldInfo secondaryField = typeof(NativeGameplayPlacement).GetField("_secondaryHooks", Hidden);
        FieldInfo problemField = typeof(NativeGameplayPlacement).GetField("_hookProblem", Hidden);
        object oldInstalled = installedField.GetValue(null), oldPrimary = primaryField.GetValue(null),
            oldSecondary = secondaryField.GetValue(null), oldProblem = problemField.GetValue(null);
        string hookText;
        try
        {
            installedField.SetValue(null, true);
            primaryField.SetValue(null, 1);
            secondaryField.SetValue(null, 1);
            problemField.SetValue(null, "地图放置输入部分未就绪，部分原生光标下可能无法选点。");
            Time.unscaledTime += 1; Call("Tick");
            var hooked = UiGo.All.Single(go => go.activeInHierarchy && Descendant(go, main.gameObject)
                && go.name == "IFZ.ModPack.Gameplay");
            var hookedSummary = hooked.transform.Children.Single(child => child.gameObject.name == "Label").gameObject;
            hookText = ((Label)hookedSummary.GetComponent(typeof(Label))).text;
        }
        finally
        {
            installedField.SetValue(null, oldInstalled);
            primaryField.SetValue(null, oldPrimary);
            secondaryField.SetValue(null, oldSecondary);
            problemField.SetValue(null, oldProblem);
        }
        check("Native gameplay module: partial placement hooks keep their visible cause in the squad panel",
            hookText.Contains("部分原生光标") && hookText.Contains("地图放置输入部分未就绪"),
            hookText);
        Call("PanelClosedPostfix", main); main.ClosePanel();
        nextMine?.onClick.Invoke();
        check("Native gameplay module: closing a panel immediately retires its old command", submitted.Count == 3
            && !UiGo.All.Any(go => go.activeInHierarchy && Descendant(go, main.gameObject) && go.name.StartsWith("IFZ.ModPack.")),
            "no visible module or live callback remains");

        int opened = 0, repaired = 0;
        Set("OpenColony", (Action)(() => opened++)); Set("Repair", (Action)(() => repaired++));
        Set("ShowStructureModule", (Func<object, bool>)(target => allowed));
        var buildingGo = new UiGo("Structure panel", new[] { typeof(UiRect) }); buildingGo.AddComponent(typeof(Layout));
        var building = new StructurePanel { gameObject = buildingGo, header = CreateHeader(buildingGo), Structure = first };
        Call("StructurePreparedPostfix", building, first);
        Button repairButton = FindButton(buildingGo, "维修全基地");
        FindButton(buildingGo, "基地管理")?.onClick.Invoke(); repairButton?.onClick.Invoke();
        check("Native gameplay module: structure maintenance identifies the colony-wide repair command", opened == 1 && repaired == 1,
            "the action applies to every eligible building in the colony");
        buildingGo.transform.parent = canvas.transform;
        canvas.SetActive(false); Time.unscaledTime += 1; Call("Tick");
        building.Structure = second;
        canvas.SetActive(true); Time.unscaledTime += 1; Call("Tick");
        repairButton?.onClick.Invoke();
        check("Native gameplay module: a target replaced while hidden retires the previous structure binding",
            repaired == 1 && FindButton(buildingGo, "维修全基地") == null,
            "temporary hiding must not extend the old target's authority");
        Call("StructurePreparedPostfix", building, second);
        var popupField = typeof(DecisionPanel).GetField("_popup", Hidden);
        object popup = popupField.GetValue(null);
        popupField.SetValue(null, new BlockingPopup());
        FindButton(buildingGo, "基地管理")?.onClick.Invoke();
        secondaryDecoy?.onClick.Invoke();
        check("Native gameplay module: a newly opened native popup owns input before the next module refresh",
            opened == 1 && submitted.Count == 3, "stale native callbacks cannot replace the active popup with colony or squad actions");
        popupField.SetValue(null, popup);
        canvas.SetActive(false); Time.unscaledTime += 1; Call("Tick");
        Call("RemoveAll"); canvas.SetActive(true); secondaryDecoy?.onClick.Invoke();
        check("Native gameplay module: unload removes all instance modules and old listeners", submitted.Count == 3
            && !UiGo.All.Any(go => go.activeInHierarchy && go.name.StartsWith("IFZ.ModPack.")), "all owned UI is retired without touching native controls");
    }
}
